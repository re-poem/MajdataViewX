#nullable enable
using System.IO;
using MajdataPlay.FFmpeg;
using UnityEngine;

namespace MajdataViewX.Recording
{
    /// <summary>
    /// Creates the output files that the FFmpeg plugin records into, through the file system of this application.
    /// </summary>
    /// <remarks>
    /// The FFmpeg plugin never opens an output file by itself: it writes through <see cref="FFmpegOutputFiles.Opener"/>,
    /// and a path-based recording fails with an <see cref="System.InvalidOperationException"/> while none is installed.
    /// <see cref="Install"/> replaces the opener before any scene or FFmpeg component runs, and again after every Editor
    /// domain reload. The encoder worker calls <see cref="OpenWrite"/> on its own thread, so the implementation must be
    /// thread safe; this one keeps no state and uses a single system call.
    /// </remarks>
    internal sealed class FileSystemFFmpegOutputFileOpener : IFFmpegOutputFileOpener
    {
        /// <summary>
        /// Gets the opener that <see cref="Install"/> sets.
        /// </summary>
        internal static FileSystemFFmpegOutputFileOpener Instance { get; } = new();

        /// <summary>
        /// Makes <see cref="Instance"/> the output file opener of the FFmpeg plugin.
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
#endif
        internal static void Install()
        {
            FFmpegOutputFiles.Opener = Instance;
        }

        /// <summary>
        /// Creates a new local file for the encoder to write.
        /// </summary>
        /// <param name="path">The full local path of the file to create; its extension already selected the container.</param>
        /// <returns>A writable, seekable stream that the encoder owns and disposes.</returns>
        /// <exception cref="IOException">The file already exists or cannot be created.</exception>
        /// <exception cref="System.UnauthorizedAccessException">Creating the file is not permitted.</exception>
        public Stream OpenWrite(string path)
        {
            // An existing file is never overwritten; the caller picks a path that does not exist yet.
            return new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
        }
    }
}
