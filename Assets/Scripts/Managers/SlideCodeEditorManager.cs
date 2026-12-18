using MajdataViewX.Base;
using MajdataViewX.Notes.SlideUtils;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using static MajdataViewX.Base.MajCtx;
using Quaternion = UnityEngine.Quaternion;
using Vector2 = UnityEngine.Vector2;
using Vector3 = UnityEngine.Vector3;

namespace MajdataViewX.Managers
{
    /// <summary>
    /// <p>按住 Ctrl 打开的 slide-code 叠层编辑器</p>
    /// <p>叠层在启动时生成</p>
    /// </summary>
    [DefaultExecutionOrder(1000)]
    public class SlideCodeEditorManager : MonoBehaviour
    {
        private enum State
        {
            Idle,
            Ready,
            Building,
            Dragging
        }

        private enum HotKind
        {
            /// <summary>八个按钮，A 指令 和 circle 9</summary>
            A,

            /// <summary>B 区节点，B 指令</summary>
            B,

            /// <summary>圈心（circle 1~8），P/Q 指令</summary>
            Circle,

            /// <summary>C 节点 和 circle 0</summary>
            CenterCircle
        }

        private sealed class Hotspot
        {
            public HotKind Kind;
            public int Index;
            public SpriteRenderer Renderer;
            public Color BaseColor;
            /// <summary>菱形自身的半径，用来放宽命中</summary>
            public float Radius;
        }

        private const float DIM_ALPHA = 0.62f;
        private const float POINT_SIZE = 0.34f;
        private const float CENTER_POINT_SIZE = 0.6f;
        private static readonly Color PointColorA = new(0.35f, 0.62f, 1f, 0.95f);
        private static readonly Color PointColorB = new(1f, 0.88f, 0.3f, 0.95f);
        private static readonly Color PointColorCircle = new(1f, 0.6f, 0.16f, 0.95f);
        private static readonly Color SelectedColor = new(0.55f, 1f, 0.55f, 1f);
        private static readonly Color HoverColor = new(0.85f, 1f, 0.85f, 1f);
        private const float LINE_WIDTH = 0.05f;
        private const float CANDIDATE_LINE_WIDTH = 0.04f;
        private static readonly Color PathColor = new(0.55f, 0.9f, 1f, 0.95f);
        private static readonly Color CandidatePathColor = new(0.45f, 1f, 0.75f, 0.95f);

        // 指示点的世界命中半径
        private const float HIT_RADIUS_WORLD = 0.3f;
        // 拖动小于这个像素距离就算点击
        private const float CLICK_PIXEL_RADIUS = 10f;
        private const int PATH_SAMPLES = 192;

        // 结束会话后弹的「已复制」提示，存活时间按秒算
        private const float TOAST_SECONDS = 1f;

        /// <summary>场景里的提示文字（hint 和 toast 共用这一个对象，位置样式都在场景里摆好）</summary>
        [SerializeField]
        private TextMeshProUGUI hintText;

        /// <summary>最近一次的错误信息，没有错误时为 null</summary>
        public string LastError { get; private set; }
        
        private State _state = State.Idle;

        /// <summary>toast 的到期时间（unscaled），0 表示当前没有 toast</summary>
        private float _toastUntil;

        private readonly StringBuilder _code = new();
        private readonly List<Hotspot> _hotspots = new();
        
        private int _startIndex;
        private HotKind _currentKind;
        private int _currentIndex;
        /// <summary>按下鼠标时命中的点，也就是正在拖的那个点（绕圈的圆心或 A 节点）</summary>
        private Hotspot _dragHotspot;
        private Vector2 _dragStartScreen;
        private string _dragToken;
        private bool _dragTokenValid;
        
        private Complex _pointerWorld;

        // 每次写入往栈里压「本次字符数 + 写入前的节点」，撤销就 pop 一下截断 _code
        private readonly Stack<UndoEntry> _undoStack = new();
        private readonly struct UndoEntry
        {
            public readonly int Length;
            public readonly HotKind Kind;
            public readonly int Index;
            public readonly int StartIndex;

            public UndoEntry(int length, HotKind kind, int index, int startIndex)
            {
                Length = length;
                Kind = kind;
                Index = index;
                StartIndex = startIndex;
            }
        }

        private Camera _camera;
        private GameObject _root;
        private GameObject _overlay;
        private SpriteRenderer _dim;
        private LineRenderer _pathLine;
        private LineRenderer _candidateLine;
        private Sprite _diamondSprite;
        private Texture2D _diamondTexture;
        private Sprite _circleSprite;
        private Texture2D _circleTexture;
        private Material _spriteMaterial;
        private Material _lineMaterial;

        private string CurrentRawCode => _code.ToString();

        private void Awake()
        {
            _slideCodeEditorManager = this;
        }

        private void Start()
        {
            if (_camera == null) _camera = Camera.main;
            BuildOverlay();
            SetOverlayVisible(false);
            SetHintText(null);
        }

        private void OnDestroy()
        {
            if (_root != null) Destroy(_root);
            if (_diamondSprite != null) Destroy(_diamondSprite);
            if (_diamondTexture != null) Destroy(_diamondTexture);
            if (_circleSprite != null) Destroy(_circleSprite);
            if (_circleTexture != null) Destroy(_circleTexture);
            if (_spriteMaterial != null) Destroy(_spriteMaterial);
            if (_lineMaterial != null) Destroy(_lineMaterial);
        }

        private void Update()
        {
            if (_timeProvider.IsStart) return;

            UpdateToast();

            var keyboard = Keyboard.current;
            var ctrlDown = keyboard != null && keyboard.ctrlKey.isPressed;

            if (_state == State.Idle)
            {
                if (ctrlDown) BeginSession();
                return;
            }

            UpdateSession(keyboard, ctrlDown);

            // 中途结束（松开 Ctrl / 撤销到底）时会话已经是 Idle，提示位要留给 toast
            if (_state != State.Idle) UpdateHint();
        }
        
        private void UpdateToast()
        {
            if (_toastUntil <= 0f || Time.unscaledTime < _toastUntil) return;

            _toastUntil = 0f;
            if (_state == State.Idle) SetHintText(null);
        }

        private void UpdateSession(Keyboard keyboard, bool ctrlDown)
        {
            // Ctrl+Z 砍掉最后一次提交（Ctrl+Esc 在 Windows 上会被系统吃掉，收不到）
            if (keyboard != null && keyboard.ctrlKey.isPressed && keyboard.zKey.wasPressedThisFrame)
            {
                UndoLast();
                return;
            }

            if (!ctrlDown)
            {
                EndSession();
                return;
            }

            var mouse = Mouse.current;
            if (mouse == null) return;

            var screenPos = mouse.position.ReadValue();
            _pointerWorld = ScreenToWorld(screenPos);

            switch (_state)
            {
                case State.Ready:
                    UpdateReady(mouse);
                    break;
                case State.Building:
                    UpdateBuilding(mouse, screenPos);
                    break;
                case State.Dragging:
                    UpdateDragging(mouse, screenPos);
                    break;
            }
        }

        /// <summary>编辑中的提示：当前 code + 状态 + 报错，每帧重刷一遍</summary>
        private void UpdateHint()
        {
            var status = _state switch
            {
                State.Ready => "Choose a starting point (buttons) | Ctrl + Z to undo",
                State.Building => $"Current {Describe(_currentKind, _currentIndex)}: Click or drag one point",
                State.Dragging => $"Current {Describe(_currentKind, _currentIndex)}: Dragging",
                _ => string.Empty
            };

            var error = LastError != null ? $"\n<color=#ff8080>{LastError}</color>" : string.Empty;
            SetHintText($"slide-code: {BuildExportCode()}\n{status}{error}");
        }
        
        
        
        /// <summary>hint 和 toast 共用场景里那个文字对象，传 null 就把它收起来</summary>
        private void SetHintText(string text)
        {
            if (hintText == null) return;

            hintText.SetText(text ?? string.Empty);

            var visible = !string.IsNullOrEmpty(text);
            if (hintText.gameObject.activeSelf != visible) hintText.gameObject.SetActive(visible);
        }
        

        // ========== ========== ========== ========== ========== ==========
        // 会话流转

        private void BeginSession()
        {
            ResetSessionState();
            LastError = null;
            _toastUntil = 0f;
            SetOverlayVisible(true);
            _state = State.Ready;
            RefreshPreview(null);
            UpdateHint();
        }

        private void EndSession()
        {
            string exported = null;

            if (_code.Length >= 2)
            {
                // 校验用补了 K 的临时串（parser 要求以 K 结尾），导出用真正想要的写法
                if (TryParseWithTail(CurrentRawCode, out _, out var error))
                {
                    exported = BuildExportCode();
                    Debug.Log($"[SlideCodeEditor] Exported: {exported}");
                }
                else
                {
                    Warn($"Failed: {error}");
                }
            }
            else if (_code.Length == 1)
            {
                Warn("There is a starting point only.");
            }

            if (exported != null)
            {
                GUIUtility.systemCopyBuffer = exported;
                Toast("Copied to clipboard");
            }
            else
            {
                // 没有导出内容，编辑时的提示直接收掉
                SetHintText(null);
            }

            _state = State.Idle;
            _dragHotspot = null;
            SetOverlayVisible(false);
        }
        
        private void ResetSessionState()
        {
            _code.Clear();
            _currentKind = HotKind.A;
            _currentIndex = 0;
            _startIndex = 0;
            _dragHotspot = null;
            _dragToken = null;
            _dragTokenValid = false;
            _undoStack.Clear();
            if (_pathLine != null) _pathLine.positionCount = 0;
            if (_candidateLine != null) _candidateLine.positionCount = 0;
            Highlight();
        }

        /// <summary>撤销：pop 出上一次写入，截断 _code 并把节点退回去</summary>
        private void UndoLast()
        {
            if (_undoStack.Count == 0)
                return;

            var entry = _undoStack.Pop();
            _code.Length = Mathf.Max(0, _code.Length - entry.Length);
            _currentKind = entry.Kind;
            _currentIndex = entry.Index;
            _startIndex = entry.StartIndex;

            _dragHotspot = null;
            _dragToken = null;
            _dragTokenValid = false;

            RefreshPreview(null);
            if (_code.Length == 0)
            {
                _state = State.Ready;
                _currentKind = HotKind.A;
                _currentIndex = 0;
                _startIndex = 0;
            }
            else
            {
                _state = State.Building;
            }

            Highlight();
        }

        /// <summary>记一次写入：字符数 + 写入前的节点状态</summary>
        private void PushUndo(int length, HotKind kind, int index, int startIndex)
        {
            if (length > 0) _undoStack.Push(new UndoEntry(length, kind, index, startIndex));
            LastError = null;   // 真正写入成功，把上一次的报错清掉
        }



        // ========== ========== ========== ========== ========== ==========
        // 各状态的输入处理

        private void UpdateReady(Mouse mouse)
        {
            HighlightByPointer();

            if (!mouse.leftButton.wasPressedThisFrame) return;

            if (!TryPointerHit(out var hotspot) || hotspot.Kind != HotKind.A)
            {
                Warn("The starting point must be on button ring");
                return;
            }

            PushUndo(1, HotKind.A, 0, 0);
            _startIndex = hotspot.Index;
            _currentKind = HotKind.A;
            _currentIndex = hotspot.Index;
            _code.Append(hotspot.Index);
            _state = State.Building;
            RefreshPreview(null);
            Highlight();
        }

        private void UpdateBuilding(Mouse mouse, Vector2 screenPos)
        {
            if (mouse.leftButton.wasPressedThisFrame)
            {
                if (!TryPointerHit(out var hotspot))
                {
                    return;
                }

                // A 和圈心进拖拽；B 没有对应的圈，直接当点击
                if (hotspot.Kind == HotKind.B)
                    SubmitNode(hotspot);
                else
                    BeginDrag(hotspot, screenPos);
                return;
            }

            HighlightByPointer();
        }

        private void UpdateDragging(Mouse mouse, Vector2 screenPos)
        {
            if (mouse.leftButton.isPressed)
            {
                // 拖拽只负责 P/Q（绕向由拖拽方向决定），终点靠后续点击决定
                _dragToken = BuildDragToken(screenPos, out _dragTokenValid);
                RefreshPreview(_dragTokenValid ? _dragToken : null);
                return;
            }

            // 极快的点击可能在进入拖拽的同一帧就松开了，这里兜底提交
            FinishDrag(screenPos);
        }

        #region 指令构建
        
        private void SubmitNode(Hotspot hotspot)
        {
            var token = hotspot.Kind == HotKind.A ? "A" + hotspot.Index : "B" + hotspot.Index;

            // 只有“上一条已经是这个节点”才算重复；PQ 之后节点没变，但仍然可以再点回来
            if (EndsWith(token))
            {
                Warn($"Duplicated {Describe(hotspot)}");
                return;
            }

            // 先切到目标节点再校验，这样结尾的 K 方位和真正写入的一致
            var lastKind = _currentKind;
            var lastIndex = _currentIndex;

            _currentKind = hotspot.Kind;
            _currentIndex = hotspot.Index;

            if (!TryAppend(token, out var error))
            {
                _currentKind = lastKind;
                _currentIndex = lastIndex;
                Warn($"Unable to reach {Describe(hotspot)}: {error}");
                return;
            }

            PushUndo(token.Length, lastKind, lastIndex, _startIndex);
            _code.Append(token);
            RefreshPreview(null);
            Highlight();
        }

        private void BeginDrag(Hotspot hotspot, Vector2 screenPos)
        {
            _dragHotspot = hotspot;
            _dragStartScreen = screenPos;
            _dragToken = null;
            _dragTokenValid = false;
            _state = State.Dragging;
            RefreshPreview(null);
        }

        private void FinishDrag(Vector2 screenPos)
        {
            var moved = (screenPos - _dragStartScreen).magnitude;
            var hotspot = _dragHotspot;

            _dragHotspot = null;
            _dragToken = null;
            _dragTokenValid = false;
            _state = State.Building;

            if (hotspot == null)
            {
                RefreshPreview(null);
                return;
            }

            if (moved < CLICK_PIXEL_RADIUS)
            {
                // 没拖动：A/B 是普通节点指令，C 是 C 指令，其它圈心补一条绕圈
                switch (hotspot.Kind)
                {
                    case HotKind.A:
                    case HotKind.B:
                        SubmitNode(hotspot);
                        break;
                    case HotKind.CenterCircle:
                        SubmitCenterNode();
                        break;
                    default:
                        // 没拖动就没有方向可言，按默认的 P（逆时针）走
                        SubmitOrbit(hotspot, true);
                        break;
                }
                return;
            }

            // 拖拽方向决定绕向
            var isCcw = ComputeCcw(hotspot);

            // B 没有对应的圈，拖拽没有意义
            if (hotspot.Kind == HotKind.B)
            {
                RefreshPreview(null);
                return;
            }

            SubmitOrbit(hotspot, isCcw);
        }

        private void SubmitCenterNode()
        {
            if (EndsWith("C"))
            {
                Warn("Duplicated C");
                RefreshPreview(null);
                return;
            }

            var lastKind = _currentKind;
            var lastIndex = _currentIndex;

            // 先切到 C 再校验：C 上的结尾 K 方位取起点方位
            _currentKind = HotKind.CenterCircle;
            _currentIndex = 0;

            if (!TryAppend("C", out var error))
            {
                _currentKind = lastKind;
                _currentIndex = lastIndex;
                Warn($"Unable to reach C: {error}");
                RefreshPreview(null);
                return;
            }

            PushUndo(1, lastKind, lastIndex, _startIndex);
            _code.Append('C');
            RefreshPreview(null);
            Highlight();
        }

        /// <summary>追加一条 P/Q 指令，例如从 C 拖出来的 P0</summary>
        private void SubmitOrbit(Hotspot hotspot, bool isCcw)
        {
            var orbitToken = (isCcw ? "P" : "Q") + ResolveCircleIndex(hotspot);

            if (!ValidateDrag(hotspot, isCcw, out var error))
            {
                Warn($"Unable to go around {orbitToken}: {error}");
                RefreshPreview(null);
                return;
            }

            PushUndo(orbitToken.Length, _currentKind, _currentIndex, _startIndex);
            _code.Append(orbitToken);

            RefreshPreview(null);
            Highlight();
        }

        /// <summary>把指针的拖拽方向翻译成 token，位移不足时返回 null</summary>
        private string BuildDragToken(Vector2 screenPos, out bool valid)
        {
            valid = false;
            var hotspot = _dragHotspot;
            if (hotspot == null) return null;
            if ((screenPos - _dragStartScreen).magnitude < CLICK_PIXEL_RADIUS) return null;

            var isCcw = ComputeCcw(hotspot);

            valid = ValidateDrag(hotspot, isCcw, out _);
            return BuildDragTokens(hotspot, isCcw);
        }

        /// <summary>
        /// 绕向由拖拽方向决定：指针相对「圆心 → 当前节点」往逆时针偏就是 P，往顺时针偏就是 Q
        /// </summary>
        private bool ComputeCcw(Hotspot hotspot)
        {
            var position = hotspot.Renderer.transform.position;
            var center = new Complex(position.x, position.y);

            var baseVector = HotspotToWorld(_currentKind, _currentIndex) - center;
            if (baseVector.Magnitude < MajGeo.Epsilon)
                // 当前节点正好在圆心（C）上，改用起点方向作为基准
                baseVector = MajGeo.PointGroupA(_startIndex <= 0 ? 1 : _startIndex) - center;

            var dragVector = _pointerWorld - center;
            if (dragVector.Magnitude < MajGeo.Epsilon) return true;

            return baseVector.Real * dragVector.Imaginary - baseVector.Imaginary * dragVector.Real >= 0;
        }

        /// <summary>拖拽会写入什么：A 和圈心拖出来是 P/Q</summary>
        private string BuildDragTokens(Hotspot hotspot, bool isCcw) =>
            (isCcw ? "P" : "Q") + ResolveCircleIndex(hotspot);

        /// <summary>像真的提交一样校验一次</summary>
        private bool ValidateDrag(Hotspot hotspot, bool isCcw, out string error) =>
            TryParse(CurrentRawCode + BuildDragTokens(hotspot, isCcw) + "K" + ResolveEndButton(), out _, out error);
        
        /// <summary>code 结尾是否正好是这段 token（用来判断“上一条是不是同一个节点”）</summary>
        private bool EndsWith(string token)
        {
            if (token.Length == 0 || _code.Length < token.Length) return false;
            return !token.Where((t, i) => _code[_code.Length - token.Length + i] != t).Any();
        }
        
        /// <summary>
        /// 拖拽起点对应的圈号：A 节点拖出来的是大圆（circle 9，终点必然是 A），
        /// C 处只有 circle 0，其余圈心用自己的编号
        /// </summary>
        private static int ResolveCircleIndex(Hotspot hotspot) => hotspot.Kind switch
        {
            HotKind.A => 9,
            HotKind.CenterCircle => 0,
            _ => hotspot.Index
        };

        private bool TryAppend(string token, out string error)
        {
            var candidate = CurrentRawCode + token;
            return TryParseWithTail(candidate, out _, out error);
        }
        
        #endregion

        #region 预览与校验
        
        private void RefreshPreview(string extraToken)
        {
            if (_pathLine == null) return;
            if (_candidateLine != null) _candidateLine.positionCount = 0;
            if (_code.Length == 0)
            {
                _pathLine.positionCount = 0;
                return;
            }

            var code = CurrentRawCode + (extraToken ?? string.Empty);
            if (!TryParseWithTail(code, out var path, out _))
            {
                // 失败时保留上一条能画出来的路径，不然预览会突然消失
                return;
            }

            DrawPath(_pathLine, path, PathColor);

            // 候选结果整条重画一遍放在主路径上面，用来区分“已确定”和“待写入”
            if (extraToken != null) DrawPath(_candidateLine, path, CandidatePathColor);
        }

        private void DrawPath(LineRenderer line, ParametricSlidePath path, Color color)
        {
            if (line == null || path == null) return;
            if (path.Segments.Length == 0) return;

            // 起点和结尾的 K 落在同一个按钮上时是零长路径，采样会算出 NaN，直接跳过
            if (path.GetPathLength() < MajGeo.Epsilon)
            {
                line.positionCount = 0;
                return;
            }

            // 解析时补的 K 只是为了让 parser 接受，末尾那段不是用户设计出来的，预览里裁掉
            var endT = path.Segments.Length >= 2 ? path.Fractions[^2] : 1.0;
            if (endT <= 0.0)
            {
                line.positionCount = 0;
                return;
            }

            var samples = Mathf.Max(PATH_SAMPLES, 2);
            line.positionCount = samples;
            line.startColor = color;
            line.endColor = color;
            for (var i = 0; i < samples; i++)
            {
                var t = endT * i / (samples - 1);
                var point = path.GetPointAt(t);
                line.SetPosition(i, new Vector3((float)point.Real, (float)point.Imaginary, line.transform.position.z));
            }
        }
        
        #endregion 

        #region SlideCode
        
        /// <summary>补齐结尾的 K 命令（含终点按钮）以后再解析</summary>
        private bool TryParseWithTail(string code, out ParametricSlidePath path, out string error)
        {
            if (code.Length == 0)
            {
                path = null;
                error = "slide-code is empty";
                return false;
            }

            return TryParse(code + "K" + ResolveEndButton(), out path, out error);
        }

        private static bool TryParse(string code, out ParametricSlidePath path, out string error)
        {
            path = null;
            error = null;
            try
            {
                path = SlideCodeParser.Parse(code);
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                return false;
            }
        }

        /// <summary>
        /// 结尾的 K 后面必须跟一个按钮数字：当前节点是 A/B 就用它的方位，
        /// 在 C 上则用起点方位，避免终点落在无意义的位置
        /// </summary>
        private string ResolveEndButton()
        {
            var value = _currentKind switch
            {
                HotKind.A or HotKind.B => _currentIndex,
                _ => _startIndex
            };
            return (value <= 0 ? 1 : value).ToString();
        }

        /// <summary>
        /// 导出用的 code：最后一个节点是 A 时直接写成结尾的 K{n}（语义完全一样，而且能直接喂给 parser）；
        /// 以 C、B 或 P/Q 结尾时保持原样，那几种写法没有等价的 K 形式
        /// </summary>
        private string BuildExportCode()
        {
            if (_code.Length < 3) return CurrentRawCode;

            // 末两字符是 A{n} 时改写成 K{n}
            var digit = _code[^1];
            if (_code[^2] == 'A' && char.IsDigit(digit))
                return string.Concat(_code.ToString(0, _code.Length - 2), "K", digit.ToString());

            return CurrentRawCode;
        }
        
        #endregion

        #region 叠层
        
        private void BuildOverlay()
        {
            _root = new GameObject("SlideCodeOverlay");
            _overlay = new GameObject("Overlay");
            _overlay.transform.SetParent(_root.transform, false);

            var shader = Shader.Find("Sprites/Default");
            _spriteMaterial = new Material(shader);
            _lineMaterial = new Material(shader);
            _diamondSprite = CreateDiamondSprite();
            _circleSprite = CreateCircleSprite();

            // 暗化片：正交相机视口高 10.8，放大一点把整屏盖住
            _dim = CreateSprite("Dim", _overlay.transform, _diamondSprite, 1);
            _dim.transform.position = new Vector3(0f, 0f, 1f);
            _dim.transform.localRotation = Quaternion.identity;
            _dim.transform.localScale = new Vector3(40f, 40f, 1f);
            _dim.color = new Color(0f, 0f, 0f, DIM_ALPHA);

            _pathLine = CreateLine("Path", _overlay.transform, 2, LINE_WIDTH);
            _candidateLine = CreateLine("CandidatePath", _overlay.transform, 3, CANDIDATE_LINE_WIDTH);

            for (var i = 1; i <= 8; i++)
            {
                AddPoint(HotKind.A, i, MajGeo.PointGroupA(i), PointColorA, POINT_SIZE);
                AddPoint(HotKind.B, i, MajGeo.PointGroupB(i), PointColorB, POINT_SIZE);
                AddPoint(HotKind.Circle, i, MajGeo.GetCircle(i).Center, PointColorCircle, POINT_SIZE);
            }

            // C 处只有 circle 0 一个圆；绕大圆（circle 9）改用拖拽 A 节点生成
            AddPoint(HotKind.CenterCircle, 0, Complex.Zero, PointColorCircle, CENTER_POINT_SIZE);
        }

        private void AddPoint(HotKind kind, int index, Complex point, Color color, float size)
        {
            // A/B 是菱形，圈的圆心画成实心圆
            var sprite = kind is HotKind.A or HotKind.B ? _diamondSprite : _circleSprite;
            var isDiamond = kind is HotKind.A or HotKind.B;

            var renderer = CreateSprite($"{kind}{index}", _overlay.transform, sprite, 4);
            renderer.color = color;
            renderer.transform.position = new Vector3((float)point.Real, (float)point.Imaginary, 0f);
            renderer.transform.localRotation = isDiamond ? Quaternion.Euler(0f, 0f, 45f) : Quaternion.identity;
            renderer.transform.localScale = new Vector3(size, size, 1f);

            _hotspots.Add(new Hotspot
            {
                Kind = kind,
                Index = index,
                Renderer = renderer,
                BaseColor = color,
                Radius = size * 0.5f
            });
        }

        private SpriteRenderer CreateSprite(string goName, Transform parent, Sprite sprite, int sortingOrder)
        {
            var go = new GameObject(goName);
            go.transform.SetParent(parent, false);

            var renderer = go.AddComponent<SpriteRenderer>();
            renderer.sprite = sprite;
            renderer.sharedMaterial = _spriteMaterial;
            renderer.sortingOrder = sortingOrder;
            return renderer;
        }

        private LineRenderer CreateLine(string goName, Transform parent, int sortingOrder, float width)
        {
            var go = new GameObject(goName);
            go.transform.SetParent(parent, false);

            var line = go.AddComponent<LineRenderer>();
            line.sharedMaterial = _lineMaterial;
            line.useWorldSpace = true;
            line.widthMultiplier = width;
            line.numCapVertices = 4;
            line.numCornerVertices = 4;
            line.sortingOrder = sortingOrder;
            line.positionCount = 0;
            return line;
        }

        /// <summary>生成一个 1x1 世界单位的白色方块，旋转 45 度就是菱形</summary>
        private Sprite CreateDiamondSprite()
        {
            _diamondTexture = new Texture2D(8, 8, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp
            };
            var pixels = new Color32[64];
            for (var i = 0; i < pixels.Length; i++) pixels[i] = new Color32(255, 255, 255, 255);
            _diamondTexture.SetPixels32(pixels);
            _diamondTexture.Apply();

            return Sprite.Create(_diamondTexture, new Rect(0, 0, 8, 8), new Vector2(0.5f, 0.5f), 8f);
        }

        /// <summary>生成一个 1x1 世界单位的白色圆，给圈的圆心用</summary>
        private Sprite CreateCircleSprite()
        {
            const int size = 32;
            _circleTexture = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp
            };

            var pixels = new Color32[size * size];
            var center = (size - 1) * 0.5f;
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var dx = x - center;
                    var dy = y - center;
                    var alpha = Mathf.Clamp01(center - Mathf.Sqrt(dx * dx + dy * dy));
                    pixels[y * size + x] = new Color32(255, 255, 255, (byte)(alpha * 255));
                }
            }

            _circleTexture.SetPixels32(pixels);
            _circleTexture.Apply();

            return Sprite.Create(_circleTexture, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), size);
        }

        private void SetOverlayVisible(bool visible)
        {
            if (_overlay != null) _overlay.SetActive(visible);
        }
        
        #endregion

        #region 命中

        private bool TryPointerHit(out Hotspot result)
        {
            result = null;

            var best = float.MaxValue;
            foreach (var hotspot in _hotspots)
            {
                var position = hotspot.Renderer.transform.position;
                var pointer = new Vector3((float)_pointerWorld.Real, (float)_pointerWorld.Imaginary, position.z);
                var distance = (pointer - position).magnitude - hotspot.Radius;

                if (distance > HIT_RADIUS_WORLD) continue;
                if (distance >= best) continue;
                best = distance;
                result = hotspot;
            }

            return result != null;
        }
        
        #endregion

        #region 易用性
        
        /// <summary>
        /// 高亮：当前节点用 selectedColor，额外指定的点（悬停 / 拖拽落点）用 hoverColor，
        /// 其余恢复基础色
        /// </summary>
        private void Highlight(Hotspot extra = null)
        {
            foreach (var hotspot in _hotspots)
            {
                if (extra != null && ReferenceEquals(hotspot, extra))
                {
                    hotspot.Renderer.color = HoverColor;
                    continue;
                }

                hotspot.Renderer.color =
                    hotspot.Kind == _currentKind && hotspot.Index == _currentIndex
                        ? SelectedColor
                        : hotspot.BaseColor;
            }
        }

        private void HighlightByPointer()
        {
            var has = TryPointerHit(out var hovered);
            Highlight(has ? hovered : null);

            // 悬停预览：把这个点当成“下一步点击”，实时画出点下去会产生什么路径
            if (!has || hovered == null)
            {
                RefreshPreview(null);
                return;
            }

            var token = hovered.Kind switch
            {
                HotKind.A => "A" + hovered.Index,
                HotKind.B => "B" + hovered.Index,
                HotKind.CenterCircle => "C",
                _ => null
            };

            // 圈心要拖拽才有意义，悬停不预览
            RefreshPreview(token);
        }
        
        private static string Describe(HotKind kind, int index) => kind switch
        {
            HotKind.A => $"A{index}",
            HotKind.B => $"B{index}",
            HotKind.CenterCircle => "C (circle 0)",
            _ => $"circle {index}"
        };

        private static string Describe(Hotspot hotspot) => Describe(hotspot.Kind, hotspot.Index);

        private void Toast(string message)
        {
            SetHintText(message);
            _toastUntil = Time.unscaledTime + TOAST_SECONDS;
        }

        private void Warn(string message)
        {
            LastError = message;
            Debug.LogWarning($"[SlideCodeEditor] {message}");
        }
        
        #endregion

        #region 工具
        
        private Complex ScreenToWorld(Vector2 screenPos)
        {
            // 叠层都在 z = 0 平面上，取相机到该平面的距离作为投影距离
            var depth = Mathf.Abs(_camera.transform.position.z);
            var world = _camera.ScreenToWorldPoint(new(screenPos.x, screenPos.y, depth));
            return new(world.x, world.y);
        }
        
        /// <summary>任意节点的复平面坐标</summary>
        private static Complex HotspotToWorld(HotKind kind, int index) => kind switch
        {
            HotKind.A => MajGeo.PointGroupA(index),
            HotKind.B => MajGeo.PointGroupB(index),
            _ => Complex.Zero
        };
        
        #endregion
        
    }
}
