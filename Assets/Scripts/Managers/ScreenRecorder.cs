using Cysharp.Threading.Tasks;
using JetBrains.Annotations;
using MajdataPlay.FFmpeg;
using MajdataViewX.Types.Rendering;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using static MajdataViewX.Base.MajCtx;

namespace MajdataViewX.Managers
{
    /// <summary>
    /// 导出录像。画面由同一 GameObject 上的 <see cref="FFmpegCameraCapturer"/> 采集，
    /// 音轨由 <see cref="AudioManager"/> 离线混音，停止后经 <see cref="FFmpegMediaMuxer"/> 封装进最终 MP4。
    /// </summary>
    /// <remarks>
    /// 输出文件名取谱面标题（<see cref="SanitizeFileName"/> 处理过），空标题时才用 out。
    /// 视频先写入同目录的临时文件：capturer 只录视频，封装需要已收尾的容器，
    /// 且 muxer 复制视频包、不重新编码，所以音频只能在停止之后并入。
    /// </remarks>
    public class ScreenRecorder : MonoBehaviour
    {
        /// <summary>最终输出的扩展名。</summary>
        private const string FINAL_EXT = ".mp4";
        /// <summary>仅含视频的中间文件后缀，封装成功后删除。</summary>
        private const string TEMP_EXT = ".video.mp4";
        /// <summary>没有可用标题时的输出文件名。</summary>
        private const string FALLBACK_TITLE = "out";
        /// <summary>文件名上限，给目录和扩展名留出余量。</summary>
        private const int FILE_NAME_LENGTH_MAX = 100;
        /// <summary>Windows 上不能直接当文件名用的设备名。</summary>
        private static readonly string[] ReservedFileNames =
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        };
        /// <summary>目标码率下限，避免小窗口导出码率过低。</summary>
        private const long MINIMUM_BIT_RATE = 400_000;
        /// <summary>离线导出没有实时约束，取满 <see cref="FFmpegCameraCapturer.BufferedFrameLimit"/> 允许的缓冲数以吸收编码抖动。</summary>
        private const int BUFFERED_FRAMES_MAX = 8;

        private FFmpegCameraCapturer _capturer;
        /// <summary>保留场景里配置的编码器偏好，只覆盖尺寸、帧率与码率。</summary>
        private EncoderOptions _baseOptions;

        public bool IsRecording { get; private set; }

        private void Awake()
        {
            _screenRecorder = this;
        }

        private void Start()
        {
            _capturer = GetComponent<FFmpegCameraCapturer>();
            if (_capturer == null)
            {
                _wsServer.Error("ScreenRecorder requires an FFmpegCameraCapturer on the same GameObject.");
                return;
            }

            // Options 每次录制都会被替换成新对象，这里持有的是场景序列化的那份配置。
            _baseOptions = _capturer.Options;

            // 导出走的是 Time.captureFramerate 的离线定步渲染：引擎每渲染一帧就推进恰好 1/fps，
            // 所以帧号必须按“渲染帧计数”给，缓冲也没有实时压力，直接拉满以减少丢帧。
            _capturer.CaptureClock = CameraCaptureClock.RenderFrame;
            _capturer.BufferedFrameLimit = BUFFERED_FRAMES_MAX;
        }

        public async UniTask StartRecording(string outputDirectory, [CanBeNull] string fileName,
            int fps, ExportQuality quality, [CanBeNull] Action onStart = null)
        {
            var previousVSyncCount = QualitySettings.vSyncCount;
            var previousTargetFrameRate = Application.targetFrameRate;
            QualitySettings.vSyncCount = 0;
            // 导出没有实时约束：解除引擎的帧率上限，让渲染能跑多快就跑多快，
            // 画面推进与视频帧号都由渲染帧驱动（见 Time.captureFramerate 与 RenderFrame 时钟）。
            Application.targetFrameRate = -1;
            try
            {
                await CaptureScreen(outputDirectory, fileName, fps, quality, onStart);
            }
            finally
            {
                QualitySettings.vSyncCount = previousVSyncCount;
                Application.targetFrameRate = previousTargetFrameRate;
            }
        }

        public void StopRecording()
        {
            IsRecording = false;
        }

        private async UniTask CaptureScreen(string outputDirectory, [CanBeNull] string fileName,
            int fps, ExportQuality quality, [CanBeNull] Action onStart = null)
        {
            if (fps <= 0)
            {
                _wsServer.Error("Encoding cannot start: Output frame rate must be greater than zero.");
                return;
            }

            if (_capturer == null)
            {
                _wsServer.Error("Encoding cannot start: no FFmpegCameraCapturer is attached.");
                return;
            }

            // H.264 (NV12) requires even dimensions
            // crop odd pixels so encoding always succeeds.
            var width = Screen.width & ~1;
            var height = Screen.height & ~1;
            if (width < 2 || height < 2)
            {
                _wsServer.Error($"Encoding cannot start: {Screen.width}x{Screen.height} is too small to crop.");
                return;
            }

            var stem = SanitizeFileName(fileName);
            var finalPath = Path.GetFullPath(Path.Combine(outputDirectory, stem + FINAL_EXT));
            var tempVideoPath = Path.GetFullPath(Path.Combine(outputDirectory, stem + TEMP_EXT));
            Directory.CreateDirectory(Path.GetDirectoryName(finalPath) ?? outputDirectory);

            var frameDuration = 1.0 / fps;
            var recordingElapsedTime = 0.0;
            var mixedFrames = 0L;
            var audioStarted = false;
            var capturerStopped = false;
            var outputSucceeded = false;
            // 导出期间循环收到的渲染帧数，用于和 capturer 实际收下的帧数对照：
            // RenderFrame 时钟下两者应当一致（差额只有缓冲区溢出丢掉的帧），
            // 若 capturer 收下的远少于渲染帧数，说明时间戳改按墙钟采集，导出就会退化成实时速率。
            var renderedFrames = 0L;
            var exportClock = new System.Diagnostics.Stopwatch();
            var exportSummaryLogged = false;

            // 采集时钟按渲染帧计数：导出期间引擎自由渲染，每渲染一帧就取下一个帧号写入，
            // 视频时间轴与渲染速度彻底脱钩。场景里序列化的是 WallClock（按墙钟取帧，
            // 渲染快的地方视频就快、渲染慢的地方就慢），所以每次录制都重新钉死，不依赖 Start() 的时机。
            _capturer.CaptureClock = CameraCaptureClock.RenderFrame;
            _capturer.BufferedFrameLimit = BUFFERED_FRAMES_MAX;

            _capturer.Options = CreateOptions(width, height, fps, quality);

            // 音轨的 0 号采样与视频第 0 帧是同一时刻：两者都在录制真正开始时启动。
            void OnStarted(FFmpegCameraCapturer capturer)
            {
                onStart?.Invoke();
                _audioManager.BeginRecordingAudio(_timeProvider.AudioTime, _timeProvider.CurrentSpeed);
                audioStarted = true;
            }

            // 音轨帧与视频帧共用同一个帧号：capturer 每收下一帧渲染就递增一次计数，
            // 这里按它的计数补混音频，缓冲满丢帧时音轨同步少混一帧，导出后两者严格等长。
            void MixCapturedFrames()
            {
                var capturedFrames = _capturer.CapturedFrames;
                while (mixedFrames < capturedFrames)
                {
                    var frameEndTime = recordingElapsedTime + frameDuration;
                    _audioManager.UpdateRecordingAudioFrame(recordingElapsedTime, frameEndTime);
                    recordingElapsedTime = frameEndTime;
                    mixedFrames++;
                }
            }

            IsRecording = true;
            _capturer.Started += OnStarted;
            try
            {
                File.Delete(finalPath);
                File.Delete(tempVideoPath);
                await _capturer.StartRecordingAsync(tempVideoPath);
                if (!audioStarted)
                {
                    throw new InvalidOperationException("Recording started without its audio buffer.");
                }

                exportClock.Restart();
                LogExportStart(width, height, fps, quality);

                while (IsRecording)
                {
                    await UniTask.WaitForEndOfFrame(this);
                    renderedFrames++;
                    // 录制暂停时视频时钟冻结，计时与音频一起停住，避免音画越走越偏。
                    if (_capturer.IsPaused)
                    {
                        continue;
                    }

                    MixCapturedFrames();
                }

                IsRecording = false;
                // 先停采把帧数定死，再补齐最后一帧的音频，避免停采与收尾之间多出的帧只进了视频。
                await _capturer.StopRecordingAsync();
                MixCapturedFrames();
                _audioManager.EndRecordingAudio((float)recordingElapsedTime);
                capturerStopped = true;
                exportClock.Stop();
                LogExportSummary(renderedFrames, exportClock.Elapsed.TotalSeconds);
                exportSummaryLogged = true;
                outputSucceeded = await MuxRecordingAudio(tempVideoPath, finalPath);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                _wsServer.Error(e);
            }
            finally
            {
                IsRecording = false;
                _capturer.Started -= OnStarted;
                if (!capturerStopped)
                {
                    await StopCapturerQuietlyAsync();
                }

                // 异常路径也要留下实际渲染帧率，否则中途失败时没有数据可判断是否被实时节流。
                if (!exportSummaryLogged && exportClock.IsRunning)
                {
                    exportClock.Stop();
                    LogExportSummary(renderedFrames, exportClock.Elapsed.TotalSeconds);
                }

                _audioManager.ReleaseRecordingAudio();
                if (!outputSucceeded && File.Exists(tempVideoPath))
                {
                    // 封装或录制失败时也留下可用产物，不丢弃已经编码的画面。
                    try
                    {
                        MoveReplace(tempVideoPath, finalPath);
                        outputSucceeded = true;
                    }
                    catch (Exception ex)
                    {
                        _wsServer.Error(ex);
                    }
                }

                if (outputSucceeded && File.Exists(finalPath))
                {
                    OpenFileLocation(finalPath);
                }
            }
        }

        /// <summary>记录导出开始时的引擎帧率与时间设置，方便对照各平台的节流行为。</summary>
        /// <param name="width">输出宽度。</param>
        /// <param name="height">输出高度。</param>
        /// <param name="fps">输出帧率。</param>
        /// <param name="quality">导出质量等级。</param>
        private void LogExportStart(int width, int height, int fps, ExportQuality quality)
        {
            Debug.Log($"[ScreenRecorder] 导出开始：{width}x{height}@{fps}fps，质量 {quality}；"
                + $"capturer 时钟 {_capturer.CaptureClock}，缓冲上限 {_capturer.BufferedFrameLimit}；"
                + $"vSyncCount {QualitySettings.vSyncCount}，targetFrameRate {Application.targetFrameRate}，"
                + $"captureFramerate {Time.captureFramerate}，timeScale {Time.timeScale}。");
        }

        /// <summary>记录导出结束时的实际渲染帧率与丢帧统计，用来判断导出是否退化成实时采集。</summary>
        /// <param name="renderedFrames">录制期间循环收到的渲染帧数。</param>
        /// <param name="elapsedSeconds">从开始采集到停止采集的墙钟秒数。</param>
        private void LogExportSummary(long renderedFrames, double elapsedSeconds)
        {
            var renderedFps = elapsedSeconds > 0 ? renderedFrames / elapsedSeconds : 0;
            Debug.Log($"[ScreenRecorder] 导出结束：{elapsedSeconds:F2}s 渲染 {renderedFrames} 帧（{renderedFps:F1} fps），"
                + $"capturer 收下 {_capturer.CapturedFrames} 帧、编码 {_capturer.EncodedFrames} 帧；"
                + $"丢帧 {_capturer.DroppedFrames}（无渲染帧周期 {_capturer.SourceGapFrames}，缓冲溢出 {_capturer.BufferOverflowFrames}）；"
                + $"编码器 {_capturer.EncoderName}/{_capturer.EncoderType}，GPU 转 NV12 {_capturer.UsesGpuColorConversion}。");
        }

        /// <summary>把录好的音频混入已收尾的视频，失败时保留纯视频。</summary>
        /// <param name="videoPath">capturer 写出的临时视频文件。</param>
        /// <param name="finalPath">最终输出路径。</param>
        /// <returns>True 当最终文件已经生成（带音轨或退化为纯视频）。</returns>
        private async UniTask<bool> MuxRecordingAudio(string videoPath, string finalPath)
        {
            var pcmData = _audioManager.GetRecordingBuffer(out var sampleCount);
            if (sampleCount <= 0)
            {
                _wsServer.Error("The recording audio buffer is empty; writing a video-only file.");
                MoveReplace(videoPath, finalPath);
                return true;
            }

            try
            {
                var pcmByteCount = checked(sampleCount * sizeof(float));
                UnmanagedMemoryStream pcm;
                unsafe
                {
                    var pcmPointer = (byte*)pcmData.GetUnsafeReadOnlyPtr();
                    pcm = new UnmanagedMemoryStream(pcmPointer, pcmByteCount);
                }

                await using (pcm)
                await using (var output = new FileStream(finalPath, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16))
                {
                    // 音频缓冲从录制起点开始，音轨原点与视频原点一致，不需要额外延迟。
                    await UniTask.RunOnThreadPool(() => FFmpegMediaMuxer.Mux(
                        videoPath,
                        pcm,
                        AudioManager.SAMPLE_RATE,
                        AudioManager.CHANNELS,
                        output,
                        MediaContainerFormat.MP4,
                        TimeSpan.Zero));
                }

                File.Delete(videoPath);
                return true;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Debug.LogException(e);
                _wsServer.Error(e);
                if (File.Exists(finalPath))
                {
                    File.Delete(finalPath);
                }

                MoveReplace(videoPath, finalPath);
                return true;
            }
        }

        /// <summary>把已完成的文件覆盖写入目标路径。</summary>
        /// <param name="source">源文件，移动后删除。</param>
        /// <param name="destination">目标路径，存在时被覆盖。</param>
        private static void MoveReplace(string source, string destination)
        {
            File.Copy(source, destination, true);
            File.Delete(source);
        }

        /// <summary>停止 capturer 并吞掉收尾异常，供异常路径使用。</summary>
        private async UniTask StopCapturerQuietlyAsync()
        {
            try
            {
                await _capturer.StopRecordingAsync();
            }
            catch (Exception e)
            {
                _wsServer.Error(e);
            }
        }

        
        
        /// <summary>
        ///     把标题转成安全的文件名：非法字符换成下划线，去掉首尾的点与空格，过长截断，
        ///     空标题或全是非法字符时退回 <see cref="FALLBACK_TITLE" />。
        /// </summary>
        private static string SanitizeFileName([CanBeNull] string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                return FALLBACK_TITLE;

            var invalidChars = Path.GetInvalidFileNameChars();
            var builder = new StringBuilder(fileName.Length);
            foreach (var c in fileName)
                builder.Append(Array.IndexOf(invalidChars, c) >= 0 ? '_' : c);

            var stem = builder.ToString().Trim(' ', '.');
            if (stem.Length > FILE_NAME_LENGTH_MAX)
                stem = stem.Substring(0, FILE_NAME_LENGTH_MAX).TrimEnd(' ', '.');

            if (stem.Length == 0)
                return FALLBACK_TITLE;
            // 设备名带扩展名同样被占（CON.mp4 也打不开），前面补下划线绕开
            if (Array.Exists(ReservedFileNames, reserved => stem.Equals(reserved, StringComparison.OrdinalIgnoreCase)))
                stem = "_" + stem;

            return stem;
        }

        /// <summary>把导出质量换算成编码选项，沿用场景里配置的后端、格式与线程数。</summary>
        private EncoderOptions CreateOptions(int width, int height, int fps, ExportQuality quality)
        {
            var bitsPerPixel = quality switch
            {
                ExportQuality.Low => 0.02,
                ExportQuality.Medium => 0.04,
                ExportQuality.High => 0.07,
                ExportQuality.Ultra => 0.12,
                _ => 0.07
            };
            // 目标码率按每像素每帧位数换算并取整到 kBit/s。
            // VBR 的下限（rc_min_rate）在编码器里已经是 0，压体积只能压目标与峰值；峰值只留半倍余量。
            var bitRate = Math.Max(
                (long)(width * (double)height * fps * bitsPerPixel / 1000) * 1000,
                MINIMUM_BIT_RATE);
            return new EncoderOptions
            {
                Width = width,
                Height = height,
                FrameRate = fps,
                PreferredEncoderType = _baseOptions.PreferredEncoderType,
                Format = _baseOptions.Format,
                MaximumSoftwareThreads = Math.Min(Environment.ProcessorCount, 8),
                BitRate = bitRate,
                MaximumBitRate = bitRate * 3 / 2,
                RateControlMode = VideoRateControlMode.VBR
            };
        }

        
        
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr ShellExecuteW(
            IntPtr window,
            string operation,
            string file,
            string parameters,
            string directory,
            int showCommand);
#elif UNITY_EDITOR_OSX || UNITY_STANDALONE_OSX
    [DllImport("libSystem.dylib", EntryPoint = "system")]
    private static extern int RunSystemCommand(string command);
#elif UNITY_EDITOR_LINUX || UNITY_STANDALONE_LINUX
    [DllImport("libc", EntryPoint = "system")]
    private static extern int RunSystemCommand(string command);
#endif
        private static void OpenFileLocation(string filePath)
        {
            var fullPath = Path.GetFullPath(filePath);

#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            var result = ShellExecuteW(
                IntPtr.Zero,
                "open",
                "explorer.exe",
                $"/select,\"{fullPath}\"",
                string.Empty,
                1);
            if (result.ToInt64() > 32) return;
#elif UNITY_EDITOR_OSX || UNITY_STANDALONE_OSX
        if (RunSystemCommand($"open -R {QuoteShellArgument(fullPath)}") == 0) return;
#elif UNITY_EDITOR_LINUX || UNITY_STANDALONE_LINUX
        var linuxDirectory = Path.GetDirectoryName(fullPath);
        if (linuxDirectory is not null &&
            RunSystemCommand($"xdg-open {QuoteShellArgument(linuxDirectory)} >/dev/null 2>&1 &") == 0)
            return;
#endif

            var directoryPath = Path.GetDirectoryName(fullPath);
            if (directoryPath is not null)
                Application.OpenURL(new Uri(directoryPath + Path.DirectorySeparatorChar).AbsoluteUri);
        }

#if UNITY_EDITOR_OSX || UNITY_STANDALONE_OSX || UNITY_EDITOR_LINUX || UNITY_STANDALONE_LINUX
    private static string QuoteShellArgument(string value) =>
        $"'{value.Replace("'", "'\"'\"'")}'";
#endif
    }
}
