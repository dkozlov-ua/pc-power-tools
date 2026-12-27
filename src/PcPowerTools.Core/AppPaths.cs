using System;
using System.IO;

namespace PcPowerTools.Core
{
    /// <summary>
    /// The folders the app owns. Every on-disk path the app owns goes through here, so tests (which
    /// redirect it per process) never touch the user's real settings or log.
    /// </summary>
    public static class AppPaths
    {
        private static string? _dataDirOverride;

        /// <summary>The data folder's name (the brand without spaces).</summary>
        public const string DataFolderName = "PcPowerTools";

        /// <summary>
        /// This process's data folder. The window's is %LocalAppData%\PcPowerTools (its log,
        /// downloaded updates); the installed service's is <see cref="MachineDataDir"/>
        /// (it sets it at start). A named <see cref="AppInstance"/> gets its own folder beside the
        /// window's, which its console-mode service shares. The installation is in Program
        /// Files, so an update or an uninstall never touches either.
        /// </summary>
        public static string DataDir => _dataDirOverride ?? UserDataDir;

        /// <summary>%LocalAppData%\PcPowerTools, or a named instance's folder beside it.</summary>
        public static string UserDataDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            DataFolderName + AppInstance.Suffix);

        /// <summary>%ProgramData%\PcPowerTools: the installed service's folder, which only administrators can change (<see cref="DataFolderGuard"/>).</summary>
        public static string MachineDataDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), DataFolderName);

        public static string SettingsFile => Path.Combine(DataDir, "settings.json");

        /// <summary>UPS Tools' sharing code, encrypted (<see cref="UpsCodeStore"/>).</summary>
        public static string UpsCodeFile => Path.Combine(DataDir, "ups-code.dat");

        /// <summary>The window's log.</summary>
        public static string LogFile => Path.Combine(DataDir, "app.log");

        /// <summary>The service's log: what every command did.</summary>
        public static string ServiceLogFile => Path.Combine(DataDir, "service.log");

        public static string ScriptsDir => Path.Combine(DataDir, DataFolderGuard.ScriptsFolderName);

        /// <summary>TEMP for elevated commands.</summary>
        public static string TempDir => Path.Combine(DataDir, DataFolderGuard.TempFolderName);

        /// <summary>
        /// Overrides the data folder for this process only: the installed service, the launch smoke
        /// test and the test processes, so validation never touches a user's real settings or log.
        /// </summary>
        public static void UseDataDirectoryForCurrentProcess(string? dataDir)
        {
            _dataDirOverride = string.IsNullOrWhiteSpace(dataDir) ? null : Path.GetFullPath(dataDir);
        }
    }
}
