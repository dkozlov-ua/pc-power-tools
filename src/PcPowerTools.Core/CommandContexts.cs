using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace PcPowerTools.Core
{
    /// <summary>
    /// Where commands start and what environment they get.
    ///
    /// An unelevated command gets the user's own environment, as a terminal would, and starts
    /// in their profile folder.
    ///
    /// An elevated command must not take anything from what the user can change without
    /// administrator rights, because that would let a program running as the user steer it:
    /// the user's environment variables (PATH, PSModulePath, COR_PROFILER and the like), their
    /// registry hive, their TEMP and profile folders. So it runs as SYSTEM (in the installed
    /// service) with SYSTEM's own environment, which only administrators can change, except
    /// PATH without any folder a non-administrator can add files to (a user may create folders
    /// in C:\ and ProgramData, and the machine's PATH can name one that does not exist yet),
    /// and TEMP in the service's protected folder. It starts in the scripts folder.
    /// </summary>
    public static partial class CommandContexts
    {
        /// <summary>The scripts folder, for every command: <c>powershell -NoProfile -File "%PCPOWERTOOLS_SCRIPTS%\silent.ps1"</c>.</summary>
        public const string ScriptsVariable = "PCPOWERTOOLS_SCRIPTS";

        /// <summary>True when cmd.exe reads <paramref name="value"/>, expanded into a command, as plain text.</summary>
        public static bool IsCmdSafe(string? value) =>
            value != null && !value.Any(c => char.IsControl(c) || ProfileNames.ForbiddenCharacters.Contains(c));

        /// <summary>
        /// The environment of an elevated command: <paramref name="system"/> (SYSTEM's, or the
        /// machine's alone) with PATH filtered and TEMP, TMP and PCPOWERTOOLS_SCRIPTS set. See the class remarks.
        /// </summary>
        public static Dictionary<string, string> ElevatedEnvironment(IReadOnlyDictionary<string, string> system,
            string tempDirectory, string scriptsDirectory, Func<string, string?>? checkFolder = null)
        {
            checkFolder ??= ProtectedPaths.CheckFolder;
            var environment = new Dictionary<string, string>(system, StringComparer.OrdinalIgnoreCase);

            string path = environment.TryGetValue("PATH", out string? machinePath) ? machinePath : string.Empty;
            var kept = new List<string>();
            foreach (string folder in path.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string unquoted = folder.Trim('"');
                string? problem = Path.IsPathFullyQualified(unquoted) ? checkFolder(unquoted) : "it is not a full path";
                if (problem == null) kept.Add(folder);
                else Log.DebugRateLimited("elevated-path:" + folder, $"CommandContexts: {folder} is left out of elevated commands' PATH: {problem}.",
                    TimeSpan.FromHours(1));
            }
            environment["PATH"] = string.Join(';', kept);
            environment["TEMP"] = tempDirectory;
            environment["TMP"] = tempDirectory;
            environment[ScriptsVariable] = scriptsDirectory;
            return environment;
        }

        /// <summary>
        /// The contexts of the service's console mode, where commands run as this process: an
        /// unelevated one gets this process's environment, an elevated one the machine's own
        /// (no user's variables at all), as close as this process can come to SYSTEM's.
        /// </summary>
        public static Func<bool, CommandContext> ForThisProcess(string scriptsDirectory, string tempDirectory) => elevated =>
        {
            if (!elevated)
            {
                var own = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
                    own[(string)entry.Key] = (string?)entry.Value ?? string.Empty;
                own[ScriptsVariable] = scriptsDirectory;
                return new CommandContext(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), own);
            }
            Directory.CreateDirectory(tempDirectory);
            return new CommandContext(scriptsDirectory, ElevatedEnvironment(SystemEnvironment(), tempDirectory, scriptsDirectory));
        };

        /// <summary>The machine's own environment: what Windows gives a process that has no user (CreateEnvironmentBlock with no token).</summary>
        public static Dictionary<string, string> SystemEnvironment() => FromBlock(IntPtr.Zero);

        /// <summary>The environment Windows builds for <paramref name="token"/>'s user (their own variables included).</summary>
        public static Dictionary<string, string> UserEnvironment(IntPtr token) => FromBlock(token);

        private static Dictionary<string, string> FromBlock(IntPtr token)
        {
            if (!CreateEnvironmentBlock(out IntPtr block, token, inherit: false))
                throw new InvalidOperationException($"CreateEnvironmentBlock failed ({Marshal.GetLastPInvokeError()}).");
            try
            {
                var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                IntPtr at = block;
                while (true)
                {
                    string? entry = Marshal.PtrToStringUni(at);
                    if (string.IsNullOrEmpty(entry)) break;
                    // Entries such as "=C:=C:\" (a drive's current folder) start with '='.
                    int equals = entry.IndexOf('=', 1);
                    if (equals > 0) environment[entry[..equals]] = entry[(equals + 1)..];
                    at += (entry.Length + 1) * sizeof(char);
                }
                return environment;
            }
            finally
            {
                DestroyEnvironmentBlock(block);
            }
        }

        /// <summary>An environment as CreateProcess takes it: NAME=value entries, each ended by a NUL, the list by another.</summary>
        public static string ToBlock(IReadOnlyDictionary<string, string> environment) =>
            string.Concat(environment
                .OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
                .Select(e => $"{e.Key}={e.Value}\0")) + "\0";

        [LibraryImport("userenv.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CreateEnvironmentBlock(out IntPtr environment, IntPtr token, [MarshalAs(UnmanagedType.Bool)] bool inherit);

        [LibraryImport("userenv.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DestroyEnvironmentBlock(IntPtr environment);
    }
}
