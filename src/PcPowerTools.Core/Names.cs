using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace PcPowerTools.Core
{
    /// <summary>What a profile's name may hold.</summary>
    public static class ProfileNames
    {
        /// <summary>
        /// The characters a name may not hold: cmd.exe's own. Commands see the name as
        /// PCPOWERTOOLS_PROFILE_NAME, and cmd expands %VAR% before it parses the line, so a name
        /// holding <c>&amp;</c> or <c>|</c> would become part of the command. An elevated command that
        /// uses the variable must not run what someone without administrator rights typed as a
        /// name. Parentheses stay: on their own they cannot start another command.
        /// </summary>
        public const string ForbiddenCharacters = "\"%!^&|<>";

        /// <summary><paramref name="name"/> without the characters it may not hold. Spaces are kept as typed.</summary>
        public static string Clean(string? name) =>
            new((name ?? string.Empty).Where(c => !char.IsControl(c) && !ForbiddenCharacters.Contains(c)).ToArray());
    }

    /// <summary>
    /// A stored script's name is its file name in the scripts folder: letters, digits, spaces,
    /// dots, dashes and underscores, and an extension. Anything else is removed as it is typed; a
    /// name that is still not a usable file name (no extension, a device name such as NUL) is
    /// kept in the settings but its file is not written.
    /// </summary>
    public static partial class ScriptNames
    {
        public const int MaxLength = 60;

        public static string Clean(string? name)
        {
            string kept = new((name ?? string.Empty)
                .Where(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '.' or '-' or '_')
                .ToArray());
            return kept.Length > MaxLength ? kept[..MaxLength] : kept;
        }

        /// <summary>True when <paramref name="name"/> can be written as a file of the scripts folder.</summary>
        public static bool IsValid(string? name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > MaxLength || !Pattern().IsMatch(name)) return false;
            string stem = name.Split('.')[0].TrimEnd();
            return !IsDeviceName(stem);
        }

        private static bool IsDeviceName(string stem) =>
            stem.ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
             char.IsAsciiDigit(stem[3]));

        // A name that starts with a letter, digit or underscore, ends in an extension, and
        // never ends with a dot or a space (Windows would drop them, so two names would meet).
        [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9 ._-]*\.[A-Za-z0-9]{1,8}$", RegexOptions.CultureInvariant)]
        private static partial Regex Pattern();
    }
}
