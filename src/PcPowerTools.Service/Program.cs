using System;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Threading;
using PcPowerTools.Core;

namespace PcPowerTools.Service
{
    /// <summary>
    /// PcPowerTools.Service.exe.
    ///
    /// Command line:
    ///   (none, from the Service Control Manager)   run as the PcPowerTools service
    ///   --console [--data-dir &lt;dir&gt;] [--client-rights use|edit|admin]
    ///                     run in the foreground as the current user, until Ctrl+C: development and
    ///                     the UI tests (with PCPOWERTOOLS_INSTANCE and PCPOWERTOOLS_SIMULATOR). Commands
    ///                     run as this process; --client-rights gives every client those rights
    ///                     instead of what its token says.
    ///   --smoke --data-dir &lt;dir&gt;   the packaging check: compose the service against a throwaway folder
    /// </summary>
    public static class Program
    {
        // Held for the whole life of the service process, in a static field so the GC never
        // collects it: the setup waits for it to go before it replaces the files.
        private static Mutex? _processMutex;

        public static int Main(string[] args)
        {
            if (Has(args, "--smoke")) return RunSmoke(args);
            if (Has(args, "--console")) return RunConsole(args);
            if (Environment.UserInteractive)
            {
                Console.Error.WriteLine("PcPowerTools.Service.exe runs as the PcPowerTools Windows service, which the setup installs.");
                Console.Error.WriteLine("For development: PcPowerTools.Service.exe --console [--data-dir <dir>] [--client-rights use|edit|admin]");
                return ProfileCommandChannel.ExitInvalidArguments;
            }

            _processMutex = ProcessMutex();
            using var service = new PowerService();
            ServiceBase.Run(service);
            return 0;
        }

        /// <summary>
        /// The mutex the setup waits on. SYSTEM's default permissions would let no one else see
        /// it, so the setup (elevated, but not SYSTEM) is allowed to: anyone signed in may wait on it.
        /// </summary>
        private static Mutex ProcessMutex()
        {
            var security = new MutexSecurity();
            security.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                MutexRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                MutexRights.Synchronize, AccessControlType.Allow));
            return MutexAcl.Create(initiallyOwned: false, ServiceProtocol.ProcessMutexName, out _, security);
        }

        private static int RunConsole(string[] args)
        {
            ClientRights? rights = null;
            if (Value(args, "--client-rights") is { } text)
            {
                if (!Enum.TryParse(text, ignoreCase: true, out ClientRights parsed) || !Enum.IsDefined(parsed))
                {
                    Console.Error.WriteLine($"--client-rights takes use, edit or admin, not '{text}'.");
                    return ProfileCommandChannel.ExitInvalidArguments;
                }
                rights = parsed;
            }

            using var stopped = new ManualResetEventSlim();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                stopped.Set();
            };
            using (ServiceRuntime runtime = ServiceRuntime.ForConsole(Value(args, "--data-dir"), rights))
            {
                runtime.Start();
                Console.WriteLine($"PC power tools service {ServiceRuntime.Version} in the console; Ctrl+C stops it.");
                stopped.Wait();
            }
            return 0;
        }

        /// <summary>The packaging check (scripts\Test-PublishOutput.ps1): can the published service compose itself.</summary>
        private static int RunSmoke(string[] args)
        {
            try
            {
                string dataDir = Value(args, "--data-dir") ?? throw new ArgumentException("--data-dir is required for --smoke.");
                using (ServiceRuntime runtime = ServiceRuntime.ForConsole(dataDir, fixedRights: null, pipe: false))
                {
                    ServiceState state = runtime.Core.State();
                    Log.Info($"Service smoke: {state.Settings.Profiles.Count} profile(s), scripts in {state.ScriptsFolder}.");
                }
                Log.Info("Service smoke: completed.");
                return File.Exists(AppPaths.ServiceLogFile) ? 0 : 2;
            }
            catch (Exception ex)
            {
                try { Log.Error("Service smoke failed: " + ex); } catch { }
                return 2;
            }
        }

        private static bool Has(string[] args, string name) =>
            args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

        private static string? Value(string[] args, string name)
        {
            int at = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
            return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
        }
    }
}
