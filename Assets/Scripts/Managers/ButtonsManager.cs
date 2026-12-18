using Fab.UITKDropdown;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;
using Button = UnityEngine.UIElements.Button;

namespace MajdataViewX.Managers
{
    [RequireComponent(typeof(PanelRenderer))]
    public class ButtonsManager : MonoBehaviour
    {
        private PanelRenderer _panelRenderer;
        private int _uiVersion;

        private Button _btnToggleFullscreen;
        private Button _btnShowDropdown;

        private VisualElement _ddResolutionArea;
        private Dropdown _dropdown;
        private DropdownMenu _resolutionMenu;

        private const int DEFAULT_WIDTH = 512;
        private const int DEFAULT_HEIGHT = 512;

        private static readonly (string label, int width, int height)[] Resolutions =
        {
            ("512x512", 512, 512),
            ("1280x720", 1280, 720),
            ("1080x1080", 1080, 1080),
            ("1920x1080", 1920, 1080),
            ("2560x1440", 2560, 1440),
            ("3840x2160", 3840, 2160),
        };
        
        private void Awake()
        {
            _panelRenderer = GetComponent<PanelRenderer>();
            _panelRenderer.RegisterUIReloadCallback(OnUIReload);

            _resolutionMenu = BuildResolutionMenu();
        }

        private void OnDestroy()
        {
            _panelRenderer.UnregisterUIReloadCallback(OnUIReload);
            _dropdown?.Close();
        }

        private void OnUIReload(
            PanelRenderer renderer,
            VisualElement root,
            int version)
        {
            if (_uiVersion == version)
                return;
            _uiVersion = version;

            _btnToggleFullscreen = root.Q<Button>("BtnToggleFullScreen");
            _btnToggleFullscreen.clicked += ToggleFullscreen;
            
            _btnShowDropdown = root.Q<Button>("BtnShowDropdown");
            _btnShowDropdown.clickable.clickedWithEventInfo += OpenResolutionDropdown;
            
            _ddResolutionArea = root.Q<VisualElement>("DdResolutionArea");
            _dropdown?.Close();
            _dropdown = new(root);
        }
        
        private static DropdownMenu BuildResolutionMenu()
        {
            var menu = new DropdownMenu();
            foreach (var (label, width, height) in Resolutions)
            {
                menu.AppendAction(label, _ => SetResolution(width, height));
            }

            return menu;
        }

        private void Update()
        {
            if (Keyboard.current != null && Keyboard.current.escapeKey.wasPressedThisFrame)
            {
                ToggleFullscreen();
            }
        }

        private void ToggleFullscreen()
        {
            Debug.Log("[Buttons] ToggleFullscreen");

            var resolutions = Screen.resolutions;
            Screen.fullScreenMode = FullScreenMode.FullScreenWindow;
            if (Screen.fullScreen)
            {
                Screen.SetResolution(DEFAULT_WIDTH, DEFAULT_HEIGHT, false);
            }
            else
            {
                Screen.SetResolution(resolutions[^1].width, resolutions[^1].height, true);
            }
        }

        private void OpenResolutionDropdown(EventBase evt)
        {
            if (_dropdown == null || _ddResolutionArea == null)
                return;

            _dropdown.Open(_resolutionMenu, _ddResolutionArea.worldBound, evt);
        }

        private static void SetResolution(int width, int height)
        {
            Debug.Log($"[Buttons] SetResolution: {width}x{height}");

            Screen.SetResolution(width, height, false);
        }
    }
}
