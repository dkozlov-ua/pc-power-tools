using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using PcPowerTools.Core;
using PcPowerTools.Services;

namespace PcPowerTools
{
    /// <summary>
    /// Process entry point. The smoke test, <c>--profile-set[-for]</c> and the single-instance guards
    /// all decide before WPF starts whether there is a window to run at all, so the entry point
    /// is here (StartupObject in the csproj) rather than App.xaml's.
    ///
    /// The window runs as the user and only shows and asks: the PcPowerTools service holds the
    /// settings and runs the commands (PcPowerTools.Service).
    ///
    /// Command line:
    ///   (none)                    open the window, or the running app's window
    ///   --background              start in the tray without opening the window (logon, an update's relaunch)
    ///   --admin                   the administrator window, which the tray's "Edit as administrator"
    ///                             starts elevated: it can change commands that run as administrator
    ///   --profile-set &lt;name&gt;     ask the service to switch to a profile and wait for its commands;
    ///                             exit code 0 applied, 1 bad arguments, 2 no such profile, 3 a command
    ///                             failed, 4 the service did not answer, 5 another profile was chosen meanwhile
    ///   --profile-set-for &lt;source&gt; the same for the profile linked to ac, usbc, battery or ups (2: none is),
    ///                             without changing which profile is linked
    ///   --smoke --data-dir &lt;dir&gt;  the packaging check: compose the window's services against a throwaway folder
    /// </summary>
    public static class Program
    {
        // Held for the whole life of the process. In a static field so the GC never collects it
        // (and releases the mutex) while the app runs.
        private static Mutex? _singleInstanceMutex;

        // installer\PcPowerTools.iss waits on these for the windows to exit before it replaces the
        // files: InstallerScriptTests pins them. A named AppInstance appends its suffix.
        internal const string SingleInstanceMutexName = "Local\\PcPowerTools-SingleInstance";
        internal const string AdminMutexName = "Local\\PcPowerTools-Admin";

        internal const string ProfileSetArgument = "--profile-set";
        internal const string ProfileSetForArgument = "--profile-set-for";
        internal const string AdminArgument = "--admin";

        // Set by a second launch: the running window opens.
        private static string ShowSignalName => $"Local\\PcPowerTools{AppInstance.Suffix}-Show";
        private static string AdminShowSignalName => $"Local\\PcPowerTools{AppInstance.Suffix}-AdminShow";

        internal static EventWaitHandle? ShowSignal { get; private set; }

        internal static bool StartsInBackground { get; private set; }

        /// <summary>This process is the administrator window rather than the tray.</summary>
        internal static bool IsAdminWindow { get; private set; }

        /// <summary>The service's pipe: the installed service's, or a named instance's console-mode service.</summary>
        internal static string ServicePipeName => ServiceProtocol.PipeName(AppInstance.Suffix);

        /// <summary>The app talks to the installed service only once it has checked it is that (<see cref="ServiceClient"/>).</summary>
        internal static bool VerifyService => AppInstance.Suffix.Length == 0;

        internal static string Version =>
            "v" + (Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "?");

        [STAThread]
        public static int Main(string[] args)
        {
            if (HasArgument(args, "--smoke"))
                return RunLaunchSmoke(args);

            int at = Array.FindIndex(args, a => string.Equals(a, ProfileSetArgument, StringComparison.OrdinalIgnoreCase));
            if (at >= 0)
            {
                if (at + 1 >= args.Length || string.IsNullOrWhiteSpace(args[at + 1]))
                {
                    try { Log.Error("Command line: --profile-set needs a profile name."); } catch { }
                    return ProfileCommandChannel.ExitInvalidArguments;
                }
                return ProfileSet(args[at + 1].Trim());
            }

            at = Array.FindIndex(args, a => string.Equals(a, ProfileSetForArgument, StringComparison.OrdinalIgnoreCase));
            if (at >= 0)
            {
                if (at + 1 >= args.Length || !PowerSourceText.TryParse(args[at + 1], out PowerSource source))
                {
                    const string usage = "--profile-set-for needs a power source: ac, usbc, battery or ups.";
                    try { Log.Error("Command line: " + usage); } catch { }
                    Console.Error.WriteLine(usage);
                    return ProfileCommandChannel.ExitInvalidArguments;
                }
                return ProfileSetFor(source);
            }

            IsAdminWindow = HasArgument(args, AdminArgument);
            // Elevated, the administrator window takes no direction from the user's environment:
            // it talks to the installed service only, and writes only to its protected folder.
            if (IsAdminWindow && ClientIdentity.OfCurrentProcess() == ClientRights.Admin) AppInstance.IgnoreEnvironment();
            string mutexName = (IsAdminWindow ? AdminMutexName : SingleInstanceMutexName) + AppInstance.Suffix;
            string showName = IsAdminWindow ? AdminShowSignalName : ShowSignalName;

            // Two trays would show every notification twice, so a second instance bows out, and
            // so does a second administrator window. "Local\": one per signed-in user session.
            _singleInstanceMutex = new Mutex(initiallyOwned: true, mutexName, out bool createdNew);
            if (!createdNew)
            {
                // A plain second launch, such as the Start menu shortcut: open the running window.
                if (!HasArgument(args, StartupManager.BackgroundArgument))
                {
                    try
                    {
                        using var running = EventWaitHandle.OpenExisting(showName);
                        running.Set();
                    }
                    catch (Exception ex) { try { Log.Info($"Could not ask the running app to open: {ex.Message}"); } catch { } }
                }
                return 0;
            }

            StartsInBackground = !IsAdminWindow && HasArgument(args, StartupManager.BackgroundArgument);
            ShowSignal = new EventWaitHandle(false, EventResetMode.AutoReset, showName);

            var app = new App { IsStartedByMain = true };
            app.InitializeComponent();
            return app.Run();
        }

        private static int ProfileSet(string profileName) => Report($"{ProfileSetArgument} {profileName}",
            ProfileCommandChannel.SendAsync(profileName, TimeSpan.FromSeconds(10), ServicePipeName, VerifyService).GetAwaiter().GetResult());

        private static int ProfileSetFor(PowerSource source) => Report($"{ProfileSetForArgument} {PowerSourceText.Token(source)}",
            ProfileCommandChannel.SendForSourceAsync(source, TimeSpan.FromSeconds(10), ServicePipeName, VerifyService).GetAwaiter().GetResult());

        private static int Report(string what, ApplyResult? result)
        {
            int code = ProfileCommandChannel.ExitCode(result?.Outcome);
            try { Log.Info($"{what}: {result?.Outcome.ToString() ?? "no answer"} (exit {code}). {result?.Message}"); } catch { }
            if (result?.Message is { Length: > 0 } message) Console.Error.WriteLine(message);
            else if (result == null) Console.Error.WriteLine(RemotePowerService.NotRunning);
            return code;
        }

        private static bool HasArgument(string[] args, string name) =>
            args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

        /// <summary>The packaging check (scripts\Test-PublishOutput.ps1): can the published app compose itself.</summary>
        private static int RunLaunchSmoke(string[] args)
        {
            try
            {
                int at = Array.FindIndex(args, a => string.Equals(a, "--data-dir", StringComparison.OrdinalIgnoreCase));
                if (at < 0 || at + 1 >= args.Length) throw new ArgumentException("--data-dir is required for --smoke.");
                AppPaths.UseDataDirectoryForCurrentProcess(args[at + 1]);
                Directory.CreateDirectory(AppPaths.DataDir);
                Log.Initialize(AppPaths.LogFile);
                Log.Info($"Launch smoke: starting {Version}, data dir {AppPaths.DataDir}.");

                using (var service = new RemotePowerService(ServicePipeName, VerifyService))
                {
                    Log.Info($"Launch smoke: {service.Current.Profiles.Count} profile(s) before connecting; {service.Problem}");
                }
                var icon = TrayIconRenderer.RenderIco(ProfileColors.Default, [16, 32]);
                Log.Info($"Launch smoke: tray icon drawn ({icon.Length} bytes).");

                Log.Info("Launch smoke: completed.");
                return File.Exists(AppPaths.LogFile) ? 0 : 2;
            }
            catch (Exception ex)
            {
                try { Log.Error("Launch smoke failed: " + ex); } catch { }
                return 2;
            }
        }
    }
}
