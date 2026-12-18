using System;
using System.IO;
using System.Runtime.InteropServices;
using JetBrains.Annotations;
using ManagedBass;
using UnityEngine;

namespace MajdataViewX.Base
{
    /// <summary>
    ///     路径约定与 MajdataEdit-NeoX 一致：<see cref="MajBase" /> 是程序目录（Velopack 的 <c>current</c>，
    ///     更新时整个替换，只能当只读用），<see cref="MajData" /> 是可写数据目录。
    ///     Skin / SFX / Record 这类会被用户改动的东西一律落在 <see cref="MajData" />。
    /// </summary>
    public static class MajEnv
    {
#if UNITY_EDITOR || UNITY_STANDALONE_WIN || UNITY_STANDALONE_OSX || UNITY_STANDALONE_LINUX
        // Application.dataPath 的上一级就是程序目录：编辑器下是项目根，打包后是 exe 目录（macOS 上是 xxx.app）。
        // 不用 AppDomain.BaseDirectory，Unity 的 Mono 会给空串。
        public static readonly string MajBase = new DirectoryInfo(Application.dataPath).Parent!.FullName;
#else // Android / iOS / ...
        public static string MajBase => Application.persistentDataPath;
#endif

#if UNITY_STANDALONE_WIN || UNITY_STANDALONE_OSX || UNITY_STANDALONE_LINUX
        // Velopack 布局下程序目录是 <root>/current，更新时整个替换；可写数据放 <root>，才不会跟着没了
        public static readonly string MajData = FindVelopackRoot(MajBase) ?? MajBase;
#else
        public static string MajData => MajBase;
#endif

        /// <summary>
        ///     Velopack 布局的根目录，即 <c>current</c> 的上一级；不在布局里（开发直跑、手动解包）返回 null。
        ///     macOS 上程序在 <c>current/xxx.app/Contents</c> 里，所以一路往上找，不只看上一层。
        /// </summary>
        [CanBeNull]
        private static string FindVelopackRoot(string baseDirectory)
        {
            for (var directory = new DirectoryInfo(baseDirectory); directory is not null; directory = directory.Parent)
            {
                if (!string.Equals(directory.Name, "current", StringComparison.OrdinalIgnoreCase))
                    continue;

                var root = directory.Parent?.FullName;
                if (root is null)
                    return null;

                if (File.Exists(Path.Combine(root, "Update.exe")) || Directory.Exists(Path.Combine(root, "packages")))
                    return root;
            }

            return null;
        }

        /// <summary>
        ///     程序目录下的路径：随包分发的只读资源。
        /// </summary>
        public static string GetBasePath(string relativePath) =>
            Path.Combine(MajBase, relativePath);

        /// <summary>
        ///     可写数据目录下的路径：用户资源、录像、设置。
        /// </summary>
        public static string GetDataPath(string relativePath) =>
            Path.Combine(MajData, relativePath);

        /// <summary>
        /// 打包后首次启动时复制到安装目录的资源（Android 上在 APK 内），
        /// </summary>
        private static readonly string[] BaseResourceDirectories = { "Skin", "SFX" };

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        [UsedImplicitly]
        private static void InitializeBaseResources()
        {
            try
            {
                Directory.CreateDirectory(MajData);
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
            var destination = GetDataPath(directoryName);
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
                // .meta 只对 Unity 工程自身有意义，MajData 下用不到
                if (Path.GetExtension(file).Equals(".meta", StringComparison.OrdinalIgnoreCase))
                    continue;

                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), false);
            }
        }


        public const string PlayheadShmName = "majdata_playhead";
        public static string RecordingDirectory => GetDataPath("Record");
        public static string SkinDirectory => GetDataPath("Skin");
        public static string SfxDirectory => GetDataPath("SFX");
    }
}
