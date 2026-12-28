using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using PcPowerTools.Core;
using PcPowerTools.Services;
using PcPowerTools.ViewModels;

namespace PcPowerTools
{
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1001:Types that own disposable fields should be disposable",
        Justification = "WPF owns the Application's lifetime; OnExit disposes them.")]
    public partial class App : Application
    {
        private RemotePowerService? _service;
        private MainViewModel? _viewModel;
        private MainWindow? _window;
        private SettingsWindow? _adminWindow;
        private TrayIcon? _tray;
        private RegisteredWaitHandle? _showWait;

        /// <summary>
        /// Set by Program.Main alone. WPF queues OnStartup from the Application's constructor, not
        /// from Run: a test that only wants the resources would start the real app too, with a tray
        /// icon and a window that change the installed service's settings and switch its profiles.
        /// </summary>
        internal bool IsStartedByMain { get; init; }

        protected override void OnStartup(StartupEventArgs e)
        {
            if (!IsStartedByMain) return;

            // The file sink first: a WinExe's console output goes nowhere.
            InitializeLog();
            try
            {
                bool admin = Program.IsAdminWindow;
                Log.Info($"App.OnStartup: starting {Program.Version}{AppInstance.Suffix}{(admin ? " (administrator window)" : string.Empty)}...");
                base.OnStartup(e);

                _service = new RemotePowerService(Program.ServicePipeName, Program.VerifyService);
                bool simulated = Simulator.IsRequested;

                var updater = new UpdateService();
                if (!admin)
                {
                    StartupManager.EnableByDefaultForFreshInstall(updater.IsInstallation);
                    // Self-heal a stale Run value (another path, an old command line) so logon never
                    // starts an old binary. Installations only: a dev run must not steal it.
                    StartupManager.RepairIfStale(updater.IsInstallation);
                    UpdateService.DeleteDownloadedSetups();
                }

                _viewModel = new MainViewModel(_service, updater, StartupManager.Instance,
                    post: action => Dispatcher.BeginInvoke(action),
                    exit: Shutdown,
                    openFolder: simulated
                        ? path => Log.Info($"Simulator: would open {path}.")
                        : path => Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true })?.Dispose(),
                    editAsAdministrator: admin ? null : LaunchAdminWindow,
                    isAdminWindow: admin);
                if (admin)
                {
                    // The administrator window is the settings alone, a window of its own: closing it ends this process.
                    _adminWindow = new SettingsWindow(_viewModel, isAdminWindow: true);
                    MainWindow = _adminWindow;
                    ShutdownMode = ShutdownMode.OnMainWindowClose;
                }
                else
                {
                    _window = new MainWindow(_viewModel);
                    MainWindow = _window;
                    _tray = new TrayIcon(
                        toggleWindow: _window.Toggle,
                        showWindow: _window.ShowFlyout,
                        selectProfile: id => SafeAsync.FireAndForget(() => _viewModel.SelectProfileAsync(id), "Tray profile"),
                        exit: Shutdown);
                    _service.SettingsChanged += OnSettingsChanged;
                    _tray.Update(_service.Current);
                    // Under the simulator a notification is only logged (the service logs every one).
                    if (!simulated) _service.Notified += OnNotified;
                }

                _viewModel.Start();
                _service.Start();

                // A second launch (the Start menu shortcut, say) opens this window.
                if (Program.ShowSignal is { } signal)
                {
                    _showWait = ThreadPool.RegisterWaitForSingleObject(signal,
                        (_, _) => Dispatcher.BeginInvoke(Show),
                        null, Timeout.Infinite, executeOnlyOnce: false);
                }

                if (admin || !Program.StartsInBackground)
                    Show();

                Log.Info("App.OnStartup: started.");
            }
            catch (Exception ex)
            {
                Log.Error("CRITICAL STARTUP ERROR: " + ex);
                Shutdown(-1);
            }
        }

        private void Show()
        {
            if (_adminWindow != null) _adminWindow.ShowAlone();
            else _window?.ShowFlyout();
        }

        /// <summary>
        /// The tray's log is in the user's data folder. The administrator window runs elevated,
        /// so it must not write where the user's programs can (a link there could aim its writes
        /// at any file): it logs into the service's protected folder, and only when that is
        /// there and protected; a named instance (the UI tests) logs beside the tray.
        /// </summary>
        private static void InitializeLog()
        {
            if (!Program.IsAdminWindow)
            {
                Log.Initialize();
                return;
            }
            if (AppInstance.Suffix.Length > 0)
            {
                Log.Initialize(Path.Combine(AppPaths.DataDir, "admin.log"));
                return;
            }
            string folder = AppPaths.MachineDataDir;
            if (Directory.Exists(folder) && ProtectedPaths.CheckFolder(folder) == null)
                Log.Initialize(Path.Combine(folder, "admin.log"));
        }

        /// <summary>"Edit as administrator": the administrator window, elevated, after Windows asks.</summary>
        private static void LaunchAdminWindow()
        {
            try
            {
                string exe = Environment.ProcessPath ?? throw new InvalidOperationException("The executable path is unknown.");
                var psi = new ProcessStartInfo(exe, Program.AdminArgument)
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = AppContext.BaseDirectory,
                };
                Process.Start(psi)?.Dispose();
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED: the user said no
            {
                Log.Info("App: the administrator window was not allowed.");
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                Log.Error($"App: could not start the administrator window: {ex.Message}");
            }
        }

        private void OnSettingsChanged() =>
            Dispatcher.BeginInvoke(() => { if (_service != null) _tray?.Update(_service.Current); });

        private void OnNotified(string title, string text) => Dispatcher.BeginInvoke(() => _tray?.Notify(title, text));

        protected override void OnExit(ExitEventArgs e)
        {
            if (_service != null)
            {
                _service.SettingsChanged -= OnSettingsChanged;
                _service.Notified -= OnNotified;
            }
            _showWait?.Unregister(null);
            _viewModel?.Dispose();
            _service?.Dispose();
            _tray?.Dispose();
            _window?.CloseForExit();
            _adminWindow?.CloseForExit();
            Log.Info("App: exited.");
            base.OnExit(e);
        }

        // Once per session, so a handler that keeps throwing doesn't open a dialog each time the
        // previous one closes.
        private bool _crashDialogShown;

        private void App_DispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
        {
            Log.Error("CRITICAL RUNTIME ERROR: " + e.Exception);
            e.Handled = true;
            if (_crashDialogShown) return;
            _crashDialogShown = true;

            try
            {
                MessageBox.Show(
                    $"{e.Exception.Message}\n\nPC power tools keeps running. The details are in {AppPaths.LogFile}.",
                    "PC power tools: something went wrong", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch (Exception dialogEx)
            {
                Log.Error($"App: crash dialog failed to show: {dialogEx}");
            }
        }
    }
}
