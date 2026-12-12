#nullable enable

using Cysharp.Threading.Tasks;
using MajdataViewX.Managers;
using MajdataViewX.Types.MajSetting;
using MajdataViewX.Types.Protocol;
using MajProtocol.Generated;
using MajProtocol.Standard;
using MajProtocol.Standard.Packets;
using Newtonsoft.Json;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using static MajdataViewX.Base.MajCtx;
using Debug = UnityEngine.Debug;

namespace MajdataViewX
{
    /// <summary>
    /// MajProtocol 2.0 服务端。
    /// 传输层用 BCL 的 <see cref="WebSocket"/> 而不是示例里的 websocket-sharp：
    /// websocket-sharp 长期没有功能维护，在CoreCLR上递归读取字节流到buff的逻辑被内联，
    /// 表现为堆栈溢出。
    /// </summary>
    public class WsServer : MonoBehaviour
    {
        public static class Endpoint
        {
            public const int PORT = 8083;
            public const string SERVICE_PATH = "/majdata";
        }

        private TcpListener? _listener;
        private CancellationToken _lifetimeCancellationToken;
        private readonly List<MajdataSession> _sessions = new();

        /// <summary>待处理请求。<c>Session</c> 用来把响应发回发起方。</summary>
        internal readonly ConcurrentQueue<(MajdataSession Session, byte[] Data)> MessageQueue = new();

        private void Awake()
        {
            _wsServer = this;
        }

        // 这里是游戏及游戏外部的初始化
        private void Start()
        {
            QualitySettings.vSyncCount = 1;

            _listener = new TcpListener(IPAddress.Any, Endpoint.PORT);
            _listener.Start();
            _lifetimeCancellationToken = this.GetCancellationTokenOnDestroy();
            AcceptLoop(_lifetimeCancellationToken).Forget();
            ProcessQueue(_lifetimeCancellationToken).Forget();
        }

        private async UniTaskVoid AcceptLoop(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener!.AcceptTcpClientAsync();
                }
                catch (ObjectDisposedException) { break; } // OnDestroy 里 Stop 掉了监听器
                catch (InvalidOperationException) { break; }
                catch (Exception ex)
                {
                    // 单个连接接不下来不该拖垮整个监听循环。
                    Error(ex);
                    continue;
                }

                var session = new MajdataSession(this, client);
                lock (_sessions) _sessions.Add(session);
                session.RunAsync(cancellationToken).Forget();

                // 同上：Accept 在连接已排队时同样会同步完成，不切栈的话空载端口也会一直涨栈。
                await Task.Yield();
            }
        }

        private async UniTaskVoid ProcessQueue(CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    if (MessageQueue.TryDequeue(out var item))
                    {
                        while (_playManager is null ||
                               PlayManager.State == ViewStatus.Busy)
                            await UniTask.Yield(PlayerLoopTiming.Update, cancellationToken);

                        await item.Session.DispatchAsync(item.Data);
                    }
                    else
                    {
                        await UniTask.Yield(PlayerLoopTiming.Update, cancellationToken);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }

        internal void OnSessionClosed(MajdataSession session)
        {
            lock (_sessions) _sessions.Remove(session);
        }

        /// <summary>
        /// 记录一条播放器侧故障。
        ///
        /// MajProtocol 2.0 的响应只有 <c>accepted</c>，没有错误文本通道，
        /// 因此这里只落本地日志；协议层用 <c>accepted = false</c> 表达失败。
        /// </summary>
        public void Error<T>(T exception) where T : Exception
        {
            Debug.LogException(exception);
        }
        /// <summary>记录一条播放器侧故障（同上，只落本地日志）。</summary>
        public void Error(string errMsg)
        {
            Debug.LogError($"[WsServer] {errMsg}");
        }

        private void OnDestroy()
        {
            try { _listener?.Stop(); }
            catch (Exception ex) { Error(ex); }

            lock (_sessions)
            {
                foreach (var session in _sessions) session.Close();
                _sessions.Clear();
            }
        }
    }

    /// <summary>
    /// 每条连接一个实例：实现 <see cref="IMajProtocolServer"/> 复用协议生成的按 OpCode 路由，
    /// 同时能把应答发回本连接。握手、帧、掩码、分片都交给 <see cref="WebSocket"/>。
    /// </summary>
    internal sealed class MajdataSession : IMajProtocolServer
    {
        /// <summary>升级请求头读满这么多还没结束就放弃（正常请求头不到 1 KiB）。</summary>
        private const int MAX_HEADER_BYTES = 8 * 1024;

        /// <summary>单次 <see cref="WebSocket.ReceiveAsync"/> 的缓冲大小，也是切栈的间隔。</summary>
        private const int RECEIVE_BUFFER_SIZE = 64 * 1024;

        /// <summary>RFC 6455 规定的握手魔数。</summary>
        private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

        private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(30);

        private readonly WsServer _server;
        private readonly TcpClient _client;
        private readonly CancellationTokenSource _closed = new();
        private readonly SemaphoreSlim _sendLock = new(1, 1);

        private WebSocket? _webSocket;

        // 生成的路由接口是同步 void，天生没法在里面 await：各 On*RequestReceived 只把异步处理
        // 挂到这里，DispatchAsync 再交给主循环 await，
        // 这样 Unity API 仍然只在主线程上被访问，请求之间也保持串行。
        private UniTask _pending = UniTask.CompletedTask;

        public MajdataSession(WsServer server, TcpClient client)
        {
            _server = server;
            _client = client;
        }

        internal async UniTaskVoid RunAsync(CancellationToken lifetimeToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken, _closed.Token);
            try
            {
                // 每个请求都小（Handshake 只有 5 字节），别攒。
                _client.NoDelay = true;

                await using var stream = _client.GetStream();
                if (!await TryUpgradeAsync(stream, linked.Token)) return;

                using var webSocket = WebSocket.CreateFromStream(
                    stream,
                    isServer: true,
                    subProtocol: null,
                    keepAliveInterval: KeepAliveInterval);
                _webSocket = webSocket;
                await ReceiveLoopAsync(webSocket, linked.Token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _server.Error(ex);
            }
            finally
            {
                _webSocket = null;
                _server.OnSessionClosed(this);
                try { _client.Close(); }
                catch (Exception ex) { _server.Error(ex); }
            }
        }

        /// <summary>关掉会话：取消在途的接收/发送并断掉 socket。</summary>
        internal void Close()
        {
            try { _closed.Cancel(); }
            catch (ObjectDisposedException) { }
            try { _webSocket?.Abort(); }
            catch (Exception) { /* Abort 只负责打断，连接状态已不可信 */ }
            try { _client.Close(); }
            catch (Exception) { }
        }

        // ---- HTTP 升级 ----

        private async Task<bool> TryUpgradeAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            var header = await ReadHeaderAsync(stream, cancellationToken);
            if (header is null)
            {
                await WriteHttpResponseAsync(stream, "400 Bad Request", "Connection: close\r\n", cancellationToken);
                return false;
            }

            var lines = header.Split(new[] { "\r\n" }, StringSplitOptions.None);
            var requestLine = lines[0].Split(' ');
            if (requestLine.Length < 3 ||
                !requestLine[0].Equals("GET", StringComparison.OrdinalIgnoreCase) ||
                !requestLine[1].Equals(WsServer.Endpoint.SERVICE_PATH, StringComparison.Ordinal))
            {
                _server.Error($"unexpected request line: {lines[0]}");
                await WriteHttpResponseAsync(stream, "404 Not Found", "Connection: close\r\n", cancellationToken);
                return false;
            }

            string? upgrade = null, connection = null, version = null, key = null;
            for (var i = 1; i < lines.Length; i++)
            {
                var line = lines[i];
                var colon = line.IndexOf(':');
                if (colon <= 0) continue;

                var name = line[..colon].Trim();
                var value = line[(colon + 1)..].Trim();
                if (name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase)) upgrade = value;
                else if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase)) connection = value;
                else if (name.Equals("Sec-WebSocket-Version", StringComparison.OrdinalIgnoreCase)) version = value;
                else if (name.Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase)) key = value;
            }

            if (!string.Equals(upgrade, "websocket", StringComparison.OrdinalIgnoreCase) ||
                connection is null ||
                !connection.Contains("upgrade", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrEmpty(key))
            {
                await WriteHttpResponseAsync(stream, "400 Bad Request", "Connection: close\r\n", cancellationToken);
                return false;
            }

            if (version is not "13")
            {
                await WriteHttpResponseAsync(stream, "426 Upgrade Required",
                    "Connection: close\r\nSec-WebSocket-Version: 13\r\n", cancellationToken);
                return false;
            }

            string accept;
            using (var sha1 = SHA1.Create())
                accept = Convert.ToBase64String(sha1.ComputeHash(Encoding.ASCII.GetBytes(key + WebSocketGuid)));

            await WriteHttpResponseAsync(stream, "101 Switching Protocols",
                $"Upgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n", cancellationToken);
            return true;
        }

        /// <summary>逐字节读到请求头结束（<c>\r\n\r\n</c>）；读满上限或对面先断开返回 null。</summary>
        private static async Task<string?> ReadHeaderAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            var buffer = new byte[MAX_HEADER_BYTES];
            var length = 0;
            while (length < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(length, 1), cancellationToken);
                if (read == 0) return null;

                length += read;
                if (length >= 4 &&
                    buffer[length - 1] == (byte)'\n' && buffer[length - 2] == (byte)'\r' &&
                    buffer[length - 3] == (byte)'\n' && buffer[length - 4] == (byte)'\r')
                    return Encoding.ASCII.GetString(buffer, 0, length);
            }

            return null;
        }

        private static Task WriteHttpResponseAsync(Stream stream, string status, string headers,
            CancellationToken cancellationToken)
        {
            var bytes = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\n{headers}\r\n");
            return stream.WriteAsync(bytes, 0, bytes.Length, cancellationToken);
        }

        // ---- 帧接收 ----

        private async UniTask ReceiveLoopAsync(WebSocket webSocket, CancellationToken cancellationToken)
        {
            var buffer = new byte[RECEIVE_BUFFER_SIZE];
            using var payload = new MemoryStream();

            while (!cancellationToken.IsCancellationRequested && webSocket.State == WebSocketState.Open)
            {
                var received = await webSocket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    await webSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, string.Empty,
                        CancellationToken.None);
                    break;
                }

                if (received.Count > 0) payload.Write(buffer, 0, received.Count);
                if (!received.EndOfMessage) continue;

                // 一个 WebSocket 消息就是一条完整请求包，读完才入队。
                var data = payload.ToArray();
                payload.SetLength(0);
                if (data.Length > 0) _server.MessageQueue.Enqueue((this, data));

                // ReceiveAsync 在数据已经躺在 socket 缓冲里时会同步完成，await 不换栈；
                // 几十 MB 的谱面要读上千次，不主动让出就会一路叠到 StackOverflow。
                await Task.Yield();
            }
        }

        /// <summary>处理一个已序列化的请求包，并在主线程上等到它完成。</summary>
        internal async UniTask DispatchAsync(byte[] data)
        {
            var opCode = (OpCode)data[0];
            _pending = UniTask.CompletedTask;

            try
            {
                // 生成的路由：读 data[0] 的 OpCode，转成对应 packet 后调用下面的 On*RequestReceived。
                ((IMajProtocolServer)this).Handle(data);

                await _pending;
                Debug.Log($"[WsServer] request finished: {opCode}");
            }
            catch (Exception ex)
            {
                _server.Error(ex);
                Debug.LogError($"[WsServer] request failed: {opCode}");
            }
        }

        private async UniTask Reply(byte[] packet)
        {
            var webSocket = _webSocket;
            if (webSocket is null || webSocket.State != WebSocketState.Open) return;

            // WebSocket 不允许并发 Send，而应答可能来自不同请求的处理分支。
            await _sendLock.WaitAsync();
            try
            {
                await webSocket.SendAsync(new ArraySegment<byte>(packet), WebSocketMessageType.Binary, true,
                    _closed.Token);
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException
                                           or OperationCanceledException)
            {
                // 对面已经走了：应答丢了也无所谓，客户端会自己结算超时。
                _server.Error(ex);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        // ---- 协议路由（IMajProtocolServer）----

        void IMajProtocolServer.OnHandshakeRequestReceived(HandshakeRequest req)
        {
            _pending = HandleHandshakeAsync(req);
        }

        void IMajProtocolServer.OnFilesRequestReceived(FilesRequest req)
        {
            _pending = HandleFilesAsync(req);
        }

        void IMajProtocolServer.OnSimaiRequestReceived(SimaiRequest req)
        {
            _pending = HandleSimaiAsync(req);
        }

        void IMajProtocolServer.OnPlayRequestReceived(PlayRequest req)
        {
            _pending = HandlePlayAsync(req);
        }

        void IMajProtocolServer.OnPauseRequestReceived(PauseRequest req)
        {
            _pending = HandlePauseAsync();
        }

        void IMajProtocolServer.OnOptionsRequestReceived(OptionsRequest req)
        {
            // 纯本地状态更新，无需等待主线程帧，直接同步完成并回应答。
            _playManager.Setting(ToViewSetting(req), ToVolumeSetting(req));
            _pending = Reply(new OptionsResponse { accepted = true }.ToBytes());
        }

        void IMajProtocolServer.OnStateRequestReceived(StateRequest req)
        {
            _pending = Reply(new StateResponse
            {
                position = PlayManager.Position,
                isPlaying = PlayManager.State is ViewStatus.Playing,
            }.ToBytes());
        }

        void IMajProtocolServer.OnUnloadRequestReceived(UnloadRequest req)
        {
            _pending = HandleUnloadAsync();
        }

        // ---- 具体处理 ----
        //
        // 生成的路由接口把 On*RequestReceived 声明为同步 void，天生没法 await，
        // 所以上面每个路由只把异步体挂到 _pending 上，由 DispatchAsync 在主线程串行等待。

        private async UniTask HandleHandshakeAsync(HandshakeRequest req)
        {
            // 与示例实现一致：版本一致时不回包（客户端连上即视为成功），
            // 不匹配才回 accepted = false 并断开。
            if (req.protocolVersion == Properties.ProtocolVersion) return;

            _server.Error(
                $"protocol version mismatch: client {req.protocolVersion}, server {Properties.ProtocolVersion}");
            await Reply(new HandshakeResponse { accepted = false }.ToBytes());

            var webSocket = _webSocket;
            if (webSocket is null) return;
            try
            {
                await webSocket.CloseAsync(WebSocketCloseStatus.ProtocolError, "protocol version mismatch",
                    CancellationToken.None);
            }
            catch (Exception ex) { _server.Error(ex); }
        }

        private async UniTask HandleFilesAsync(FilesRequest req)
        {
            var accepted = await _playManager.LoadAsync(req.trackPath, req.jacketPath, req.moviePath);
            await Reply(new FilesResponse { accepted = accepted }.ToBytes());
        }

        private async UniTask HandleSimaiAsync(SimaiRequest req)
        {
            var accepted = await _playManager.ParseAsync(
                req.content,
                (float)req.offset,
                req.title,
                req.artist,
                req.difficultyValue,
                req.designer,
                req.difficultyIndex);
            await Reply(new SimaiResponse { accepted = accepted }.ToBytes());
        }

        private async UniTask HandlePlayAsync(PlayRequest req)
        {
            // 协议用两个布尔量表达播放模式，取代了旧版的 PlaybackMode 枚举。
            var mode = req.record
                ? PlaybackMode.Record
                : req.showIntroAnimation
                    ? PlaybackMode.IncludeOp
                    : PlaybackMode.Normal;

            var accepted = await _playManager.PlayAsync(mode, req.position, req.speed);
            await Reply(new PlayResponse { accepted = accepted }.ToBytes());
        }

        private async UniTask HandlePauseAsync()
        {
            var paused = await _playManager.PauseAsync();
            // 协议没有 Stop：编辑器用 Pause 表达「停下」。播放器已经不在播放时视为已达成，
            // 只有真正失败（进 Error）才回 accepted = false。
            var accepted = paused || PlayManager.State is not ViewStatus.Error;
            await Reply(new PauseResponse { accepted = accepted }.ToBytes());
        }

        private async UniTask HandleUnloadAsync()
        {
            var accepted = await _playManager.UnloadAsync();
            await Reply(new UnloadResponse { accepted = accepted }.ToBytes());
        }

        /// <summary>
        /// <see cref="OptionsRequest"/> 只给常用项留了独立字段，其余 ViewSetting 项在
        /// <c>extra</c> 里以 JSON 传递。键名与 <see cref="MajViewSetting"/> 的
        /// <c>[JsonProperty]</c> 一致，因此直接反序列化回填即可。
        /// </summary>
        private static MajViewSetting ToViewSetting(OptionsRequest req)
        {
            var setting = new MajViewSetting
            {
                TapSpeed = req.tapSpeed,
                TouchSpeed = req.touchSpeed,
            };

            if (!string.IsNullOrWhiteSpace(req.extra))
            {
                try
                {
                    JsonConvert.PopulateObject(req.extra, setting);
                }
                catch (Exception ex)
                {
                    _wsServer.Error(ex);
                }
            }

            return setting;
        }

        private static MajVolumeSetting ToVolumeSetting(OptionsRequest req) => new()
        {
            Track = req.trackVolume,
            Answer = req.answerVolume,
            Tap = req.tapVolume,
            Slide = req.slideVolume,
            Break = req.breakVolume,
            BreakSlide = req.breakSlideVolume,
            Ex = req.exVolume,
            Touch = req.touchVolume,
            Hanabi = req.hanabiVolume,
        };
    }
}
