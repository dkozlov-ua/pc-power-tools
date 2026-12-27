using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace PcPowerTools.Core
{
    /// <summary>The colours a profile can have: a palette to pick from, or any #RRGGBB.</summary>
    public static class ProfileColors
    {
        public const string Default = "#3B82F6";

        /// <summary>The swatches the window offers, in order; a new profile takes the first one not in use.</summary>
        public static IReadOnlyList<string> Palette { get; } =
        [
            "#22C55E", // green
            "#3B82F6", // blue
            "#EF4444", // red
            "#F59E0B", // amber
            "#A855F7", // purple
            "#06B6D4", // cyan
            "#EC4899", // pink
            "#64748B", // slate
        ];

        /// <summary>The colour of the tray icon while no profile is active.</summary>
        public const string NoProfile = "#808080";

        /// <summary>Whether <paramref name="value"/> is #RRGGBB.</summary>
        public static bool IsValid(string? value) =>
            value is { Length: 7 } && value[0] == '#' &&
            int.TryParse(value.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _);

        /// <summary>#RRGGBB in upper case, or null when <paramref name="value"/> is not a colour (also accepts RRGGBB).</summary>
        public static string? Normalize(string? value)
        {
            string text = (value ?? string.Empty).Trim();
            if (text.Length == 6) text = "#" + text;
            return IsValid(text) ? text.ToUpperInvariant() : null;
        }

        public static (byte R, byte G, byte B) Parse(string? value)
        {
            string hex = Normalize(value) ?? NoProfile;
            int rgb = int.Parse(hex.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            return ((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        }

        /// <summary>
        /// Whether a white glyph reads better than a black one on this colour: the tray icon's plug.
        /// By relative luminance, but with the split at 0.3 rather than WCAG's contrast crossover
        /// (0.179), which gives mid-tone blues and reds (#3B82F6, #EF4444: about 0.23) a black
        /// glyph that looks muddy at 16 px. At 0.3 the palette splits as it looks: white on blue,
        /// red, purple, pink and slate; black on green, amber and cyan (0.38 and up).
        /// </summary>
        public static bool PrefersWhiteText(string? value)
        {
            var (r, g, b) = Parse(value);
            double luminance = 0.2126 * Linear(r) + 0.7152 * Linear(g) + 0.0722 * Linear(b);
            return luminance < 0.3;
        }

        private static double Linear(byte channel)
        {
            double c = channel / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        /// <summary>The first palette colour no profile uses yet, or the palette's colours in turn once all are.</summary>
        public static string NextUnused(IEnumerable<string> used)
        {
            var taken = used.Select(Normalize).ToHashSet(StringComparer.Ordinal);
            foreach (string color in Palette)
            {
                if (!taken.Contains(color)) return color;
            }
            return Palette[taken.Count % Palette.Count];
        }
    }
}
