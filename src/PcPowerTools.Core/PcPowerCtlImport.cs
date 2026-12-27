using System;
using System.IO;
using System.Text.RegularExpressions;

namespace PcPowerTools.Core
{
    /// <summary>
    /// PC power tools continues PC Power Ctl, whose service kept the same settings.json and
    /// ups-code.dat in a folder of its own. The service's first start takes copies of both, so the
    /// profiles, the scripts and the UPS are there at once. They are copies, not a move: PC Power
    /// Ctl's uninstaller leaves its folder, and so does this.
    ///
    /// The settings say what runs as administrator, and any user may create a folder in
    /// ProgramData, so a file is taken only if no one but administrators could have changed it
    /// (<see cref="ProtectedPaths.Check"/>), as the service demands of its own folder.
    /// </summary>
    public static partial class PcPowerCtlImport
    {
        /// <summary>PC Power Ctl's data folder under %ProgramData%. On-disk identity: never rename it.</summary>
        internal const string OldDataFolderName = "PcPowerCtl";

        /// <summary>
        /// Whether settings were taken over, and what to log about it (null: nothing to say).
        /// </summary>
        public readonly record struct Result(bool Imported, string? Message);

        /// <summary>
        /// Copies PC Power Ctl's settings unless there are settings here already. For the installed
        /// service only, once its data folder is prepared and before the settings are loaded.
        /// </summary>
        public static Result ImportSettings() => ImportSettings(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), OldDataFolderName),
            AppPaths.DataDir, ProtectedPaths.Check);

        /// <param name="oldDir">PC Power Ctl's data folder.</param>
        /// <param name="dataDir">This app's.</param>
        /// <param name="check">Why a file cannot be trusted; null when it can.</param>
        internal static Result ImportSettings(string oldDir, string dataDir, Func<string, string?> check)
        {
            string source = Path.Combine(oldDir, Path.GetFileName(AppPaths.SettingsFile));
            string target = Path.Combine(dataDir, Path.GetFileName(AppPaths.SettingsFile));
            string sourceCode = Path.Combine(oldDir, Path.GetFileName(AppPaths.UpsCodeFile));
            string targetCode = Path.Combine(dataDir, Path.GetFileName(AppPaths.UpsCodeFile));
            try
            {
                if (File.Exists(target) || !File.Exists(source)) return default;
                if (check(source) is { } problem)
                    return new Result(false, $"PcPowerCtlImport: did not take over {source}: {problem}");

                // The settings last: they are what says, at the next start, that this is done.
                if (File.Exists(sourceCode) && !File.Exists(targetCode) && check(sourceCode) == null)
                    File.Copy(sourceCode, targetCode); // encrypted for SYSTEM, which this service runs as too
                string settings = TextFileStore.ReadBounded(source, SettingsStore.MaxFileBytes, (int)SettingsStore.MaxFileBytes);
                TextFileStore.WriteAtomic(target, WithNewNames(settings));
                return new Result(true, $"PcPowerCtlImport: took over the settings in {source}.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return new Result(false, $"PcPowerCtlImport: could not take over the settings in {source}: {ex.Message}");
            }
        }

        /// <summary>
        /// The commands and scripts in settings.json with what PC Power Ctl gave them under the
        /// name it has now: the environment variables, and the scripts folder where it is spelt out.
        /// </summary>
        internal static string WithNewNames(string settings) =>
            OldScriptsFolder().Replace(OldVariable().Replace(settings, "PCPOWERTOOLS_$1"), "$1PcPowerTools$2");

        [GeneratedRegex(@"\bPCPOWERCTL_(PROFILE_NAME|POWER_SOURCE|REASON|SCRIPTS)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex OldVariable();

        // One backslash is two in JSON, and four where the script itself escapes it.
        [GeneratedRegex(@"(ProgramData[%})]?\\+)PcPowerCtl(\\+scripts\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex OldScriptsFolder();
    }
}
