using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace LANCommander.Interposer
{
    /// <summary>
    /// Runs on a process <see cref="InterposerService"/> has created suspended: after the Interposer
    /// is in place and before the process runs a single instruction of its own. Add one to
    /// <see cref="InterposerService.LaunchHooks"/>.
    /// <para>
    /// This is the moment to do anything that has to be in place before the game starts: load a
    /// library of your own with <see cref="SuspendedProcess.InjectLibrary"/> (an overlay that must
    /// hook device creation, a patch that must see the game's first file read), attach a debugger
    /// or profiler, or record the process ID before anything can race it.
    /// </para>
    /// <para>
    /// The game stays suspended until every hook has returned, so a hook should finish promptly and
    /// bound anything it waits on with <paramref name="cancellationToken"/>, which is the token
    /// passed to <see cref="InterposerService.StartAsync"/>. A hook that throws fails the launch:
    /// the process is terminated and the start throws <see cref="InjectionException"/>. A hook whose
    /// work is optional should catch its own failures.
    /// </para>
    /// </summary>
    /// <param name="process">The suspended process. Valid only until the hook's task completes.</param>
    /// <param name="cancellationToken">Cancels the launch.</param>
    public delegate Task LaunchHook(SuspendedProcess process, CancellationToken cancellationToken);

    /// <summary>
    /// A process <see cref="InterposerService"/> created suspended and has not let run yet, as
    /// <see cref="LaunchHook"/>s see it. Valid only while the hooks run: once they have all returned
    /// the process is resumed, its handle closed, and every member that touches it throws.
    /// </summary>
    public sealed class SuspendedProcess
    {
        private readonly IntPtr _handle;
        private volatile bool _expired;

        internal SuspendedProcess(IntPtr handle, int processId, string executablePath, ProcessStartInfo startInfo, bool is64Bit, bool interposerLoaded)
        {
            _handle = handle;
            ProcessId = processId;
            ExecutablePath = executablePath;
            StartInfo = startInfo;
            Is64Bit = is64Bit;
            InterposerLoaded = interposerLoaded;
        }

        /// <summary>The process's ID; the same as the <see cref="Process"/> the start returns.</summary>
        public int ProcessId { get; }

        /// <summary>The full path of the executable the process runs.</summary>
        public string ExecutablePath { get; }

        /// <summary>
        /// What the process was started with. Changing it has no effect: the process already exists.
        /// </summary>
        public ProcessStartInfo StartInfo { get; }

        /// <summary>
        /// True for a 64-bit process, false for a 32-bit one -- whatever this process is. A library
        /// loaded with <see cref="InjectLibrary"/> must match.
        /// </summary>
        public bool Is64Bit { get; }

        /// <summary>
        /// True when the Interposer DLL is already loaded, as it is after
        /// <see cref="InterposerService.StartAsync"/>. False after
        /// <see cref="InterposerService.StartWithProxyAsync"/>: a proxy DLL beside the game loads
        /// with the game's imports, once the process is resumed.
        /// </summary>
        public bool InterposerLoaded { get; }

        /// <summary>
        /// The process's handle, with full access. Owned by <see cref="InterposerService"/>: do not
        /// close it, and do not keep it past the hook. Duplicate it, or open the process by
        /// <see cref="ProcessId"/>, for anything that outlives the hook.
        /// </summary>
        /// <exception cref="InvalidOperationException">The hooks have finished.</exception>
        public IntPtr Handle
        {
            get
            {
                ThrowIfExpired();
                return _handle;
            }
        }

        /// <summary>
        /// Loads a library into the process with a remote <c>LoadLibraryW</c>, and returns once its
        /// <c>DllMain</c> has run. Libraries load in the order hooks load them, after the Interposer.
        /// <para>
        /// The library must be built for the process's architecture (<see cref="Is64Bit"/>). When
        /// that is not this process's architecture, it is loaded through the
        /// <c>LANCommander.Interposer.Injector.exe</c> built for it, found where
        /// <see cref="InterposerService.Start(ProcessStartInfo, string)"/> finds its own.
        /// </para>
        /// <para>
        /// The process's main thread has not started, so the library's <c>DllMain</c> runs before
        /// the game's own static initialisers and before any of its threads. Keep the usual loader
        /// lock rules: hook and set up there, but start no work that waits on another thread.
        /// </para>
        /// </summary>
        /// <param name="libraryPath">The library to load. A relative path resolves against the current directory.</param>
        /// <exception cref="InjectionException">The library is missing, of the wrong architecture, or failed to load.</exception>
        /// <exception cref="InvalidOperationException">The hooks have finished.</exception>
        public void InjectLibrary(string libraryPath)
        {
            if (string.IsNullOrWhiteSpace(libraryPath))
                throw new ArgumentException("A library path is required.", nameof(libraryPath));

            ThrowIfExpired();

            var path = Path.GetFullPath(libraryPath);

            if (!File.Exists(path))
                throw new InjectionException($"Library not found: {path}");

            InterposerService.InjectLibrary(_handle, (uint)ProcessId, Is64Bit, path);
        }

        internal void Expire() => _expired = true;

        private void ThrowIfExpired()
        {
            if (_expired)
                throw new InvalidOperationException("The process has been resumed; a SuspendedProcess is only valid while the launch hooks run.");
        }
    }
}
