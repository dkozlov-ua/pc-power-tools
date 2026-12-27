using System;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using PcPowerTools.Core;

namespace PcPowerTools.Service
{
    /// <summary>
    /// Everything the service runs, composed by hand: the settings and the scripts folder, the
    /// controller over the power line and a command runner, and the pipe server. The installed
    /// service (<see cref="ForService"/>) keeps its data in the protected %ProgramData% folder
    /// and runs commands in the signed-in user's session; the console mode (<see cref="ForConsole"/>)
    /// keeps them in the user's data folder (a named <see cref="AppInstance"/>'s, for the UI
    /// tests) and runs them as itself, on the simulated power line when PCPOWERTOOLS_SIMULATOR names one.
    /// </summary>
    internal sealed class ServiceRuntime : IDisposable
    {
        private readonly bool _installed;
        private readonly SettingsStore _settings;
        private readonly ScriptFolder _scripts;
        private readonly Simulator? _simulator;
        private readonly IUpsWatcher _ups;
        private readonly PowerController _controller;
        private readonly ServiceCore _core;
        private readonly ServiceServer? _server;
        private string _syncedScripts = string.Empty;

        private ServiceRuntime(bool installed, ICommandRunner runner, Func<bool, CommandContext?> contexts, Simulator? simulator,
            string? pipeName, ClientRights? fixedRights)
        {
            _installed = installed;
            _simulator = simulator;
            _settings = new SettingsStore(AppPaths.SettingsFile);
            if (_settings.Problem != null) Log.Error($"ServiceRuntime: {_settings.Problem}");
            _scripts = new ScriptFolder(AppPaths.ScriptsDir);
            SyncScripts();
            _settings.Changed += SyncScripts;

            // Under the simulator the network is left alone: the UPSes on it are not the test's.
            _ups = simulator != null
                ? new SimulatedUps(simulator, _settings, AppPaths.UpsCodeFile)
                : new UpsListener(_settings, AppPaths.UpsCodeFile);
            var reader = new PowerSourceReader(simulator ?? (IPowerLine)new WindowsPowerLine(), runner, () =>
            {
                AppSettings current = _settings.Current;
                return (current.SourceDetectionCommand, current.SourceDetectionElevated);
            }, () => _ups.IsGridLost);
            var notifications = new NotificationHub();
            _controller = new PowerController(_settings, reader, runner, notifications,
                simulator != null ? TimeSpan.FromMilliseconds(300) : null,
                simulator != null ? TimeSpan.FromSeconds(1) : null);
            _core = new ServiceCore(_settings, _controller, notifications, contexts, AppPaths.DataDir, AppPaths.ScriptsDir, _ups);
            _ups.GridChanged += _controller.PowerStatusChanged;
            if (pipeName != null) _server = new ServiceServer(_core, pipeName, Version, fixedRights);
        }

        public static string Version =>
            "v" + (Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "?");

        public ServiceCore Core => _core;

        /// <summary>The installed service: %ProgramData%\PcPowerTools, checked and protected before anything is read from it.</summary>
        public static ServiceRuntime ForService()
        {
            AppPaths.UseDataDirectoryForCurrentProcess(AppPaths.MachineDataDir);
            DataFolderGuard.Prepare(AppPaths.DataDir);
            Log.Initialize(AppPaths.ServiceLogFile);
            Log.Info($"ServiceRuntime: starting the service {Version} in {AppPaths.DataDir}.");
            PcPowerCtlImport.Result import = PcPowerCtlImport.ImportSettings();
            if (import.Message != null)
            {
                if (import.Imported) Log.Info(import.Message);
                else Log.Error(import.Message);
            }
            var contexts = new SessionContexts(AppPaths.ScriptsDir, AppPaths.TempDir);
            return new ServiceRuntime(installed: true, new SessionCommandRunner(contexts), contexts.Context, simulator: null,
                ServiceProtocol.PipeName(string.Empty), fixedRights: null);
        }

        /// <summary>The console mode. <paramref name="pipe"/>: false for the launch smoke, which listens on nothing.</summary>
        public static ServiceRuntime ForConsole(string? dataDir, ClientRights? fixedRights, bool pipe = true)
        {
            if (dataDir != null) AppPaths.UseDataDirectoryForCurrentProcess(dataDir);
            Directory.CreateDirectory(AppPaths.DataDir);
            Log.Initialize(AppPaths.ServiceLogFile);
            Log.Info($"ServiceRuntime: starting {Version} in the console{AppInstance.Suffix}, data in {AppPaths.DataDir}" +
                     (fixedRights != null ? $", every client {fixedRights}." : "."));
            Simulator? simulator = Simulator.FromEnvironment();
            if (simulator != null) Log.Info($"ServiceRuntime: simulated power line from {simulator.PowerFile}.");
            Func<bool, CommandContext> contexts = CommandContexts.ForThisProcess(AppPaths.ScriptsDir, AppPaths.TempDir);
            return new ServiceRuntime(installed: false, new ShellCommandRunner(contexts), contexts, simulator,
                pipe ? ServiceProtocol.PipeName(AppInstance.Suffix) : null, fixedRights);
        }

        /// <summary>
        /// Starts listening and following the power source. The startup profile is applied once a
        /// user is signed in: at once if one is, otherwise when one signs in (<see cref="UserSignedIn"/>).
        /// </summary>
        public void Start()
        {
            _server?.Start();
            if (_simulator != null) _simulator.PowerStatusChanged += _controller.PowerStatusChanged;
            _ups.Start();
            bool apply = !_installed || SessionContexts.HasUser();
            _ = RunAsync(() => _controller.StartAsync(apply), "startup");
            Log.Info("ServiceRuntime: started.");
        }

        /// <summary>Windows reported a power status change or a wake.</summary>
        public void PowerStatusChanged()
        {
            // Under the simulator only the simulated line counts: the real charger is not the test's.
            if (_simulator == null) _controller.PowerStatusChanged();
        }

        /// <summary>A user signed in: at the console, that is when their profile starts, as the tray app's start once was.</summary>
        public void UserSignedIn(int sessionId)
        {
            if ((uint)sessionId != Native.WTSGetActiveConsoleSessionId()) return;
            Log.Info($"ServiceRuntime: a user signed in at the console (session {sessionId}).");
            _ = RunAsync(() => _controller.StartAsync(applyProfile: true), "sign-in");
        }

        private static async Task RunAsync(Func<Task> work, string what)
        {
            try
            {
                await work().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error($"ServiceRuntime: {what} failed: {ex}");
            }
        }

        /// <summary>Writes the scripts folder when the scripts changed (not on every switch of profile).</summary>
        private void SyncScripts()
        {
            AppSettings current = _settings.Current;
            string scripts = JsonSerializer.Serialize(current.Scripts);
            lock (_scripts)
            {
                if (scripts == _syncedScripts && Directory.Exists(_scripts.Directory)) return;
                _scripts.Sync(current);
                _syncedScripts = scripts;
            }
        }

        public void Dispose()
        {
            _settings.Changed -= SyncScripts;
            if (_simulator != null) _simulator.PowerStatusChanged -= _controller.PowerStatusChanged;
            _ups.GridChanged -= _controller.PowerStatusChanged;
            _server?.Dispose();
            _core.Dispose();
            _ups.Dispose();
            _controller.Dispose();
            _simulator?.Dispose();
            Log.Info("ServiceRuntime: stopped.");
        }
    }
}
