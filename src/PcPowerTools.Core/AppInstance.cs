using System;
using System.Linq;

namespace PcPowerTools.Core
{
    /// <summary>
    /// A named copy of the app with its own data folder, single-instance names, command pipe and
    /// Start with Windows value, chosen by the <c>PCPOWERTOOLS_INSTANCE</c> environment variable.
    /// The UI tests run each app they start as its own instance, so they never meet the user's
    /// running app, settings or registration. Without the variable this is the normal app and
    /// every name is unchanged. (Display tools and G-Helper call this an app "profile"; here that word
    /// means a power profile.)
    /// </summary>
    public static class AppInstance
    {
        public const string EnvironmentVariable = "PCPOWERTOOLS_INSTANCE";

        private static string? _suffix;

        /// <summary>"" for the normal app, otherwise "-" and the instance name.</summary>
        public static string Suffix => _suffix ??= FromName(Environment.GetEnvironmentVariable(EnvironmentVariable));

        /// <summary>
        /// Makes this process the normal app whatever its environment says: the elevated
        /// administrator window calls it first thing, because any program running as the user
        /// can set a user environment variable, and one must not point an elevated process at
        /// another pipe or at folders the user can write to.
        /// </summary>
        public static void IgnoreEnvironment()
        {
            _suffix = string.Empty;
            Simulator.IgnoreEnvironment();
        }

        internal static string FromName(string? name)
        {
            // Only characters that are safe in a folder, mutex, pipe and registry value name.
            string clean = new((name ?? string.Empty)
                .Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
                .Take(40)
                .ToArray());
            return clean.Length == 0 ? string.Empty : "-" + clean;
        }
    }
}
