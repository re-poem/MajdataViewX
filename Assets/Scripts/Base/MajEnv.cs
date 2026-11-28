using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using ManagedBass;
using UnityEngine;

namespace MajdataViewX.Base
{
    public static class MajEnv
    {
#if UNITY_EDITOR
        // 编辑器下，指向项目根目录（Assets 的上一级）
        public static readonly string MajBase = new DirectoryInfo(Application.dataPath).Parent!.FullName;
#elif UNITY_STANDALONE_WIN || UNITY_STANDALONE_OSX || UNITY_STANDALONE_LINUX
        // 打包后，Application.dataPath 的上一级在 Windows 下是 exe 目录
        // 但为了兼顾 Mac 等平台，用 AppContext 或者是 dataPath 的物理同级更安全
        public static string MajBase => System.AppDomain.CurrentDomain.BaseDirectory;
#else // Android / iOS / ...
        public static string MajBase => Application.persistentDataPath;
#endif

        public static string GetPath(string relativePath) =>
            Path.Combine(MajBase, relativePath);

        /// <summary>
        ///     首次启动时需要释放到 MajBase 的资源目录。
        ///     这些目录在 StreamingAssets 里，打包后位于安装目录（Android 上在 APK 内），
        /// </summary>
        private static readonly string[] BaseResourceDirectories = { "Skin", "SFX" };

        /// <summary>
        ///     初次启动初始化：把 StreamingAssets 的资源复制到 MajBase。
        ///     目标目录已存在则跳过，因此用户替换过的资源不会被覆盖。
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void InitializeBaseResources()
        {
            try
            {
                foreach (var directoryName in BaseResourceDirectories)
                    EnsureBaseResource(directoryName);
            }
            catch (Exception e)
            {
                Debug.LogError($"[MajEnv] 释放基础资源失败: {e}");
            }
        }

        private static void EnsureBaseResource(string directoryName)
        {
            var destination = GetPath(directoryName);
            if (Directory.Exists(destination))
                return;

            var source = Path.Combine(Application.streamingAssetsPath, directoryName);
            if (!Directory.Exists(source))
            {
                Debug.LogWarning($"[MajEnv] StreamingAssets 中不存在 {directoryName}，跳过释放");
                return;
            }

            CopyDirectory(source, destination);
            Debug.Log($"[MajEnv] 已释放基础资源 {directoryName} -> {destination}");
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);

            foreach (var directory in Directory.GetDirectories(source))
                CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));

            foreach (var file in Directory.GetFiles(source))
            {
                // .meta 只对 Unity 工程自身有意义，MajBase 下用不到
                if (Path.GetExtension(file).Equals(".meta", StringComparison.OrdinalIgnoreCase))
                    continue;

                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), false);
            }
        }

        public const string PlayheadShmName = "majdata_playhead";
        public static string RecordingDirectory => GetPath("Record");
    }
}
