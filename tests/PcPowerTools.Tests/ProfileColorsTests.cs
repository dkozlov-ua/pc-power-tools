using PcPowerTools.Core;
using Xunit;

namespace PcPowerTools.Tests
{
    public sealed class ProfileColorsTests
    {
        [Theory]
        [InlineData("#22c55e", "#22C55E")]
        [InlineData("22C55E", "#22C55E")]
        [InlineData("  #abcdef ", "#ABCDEF")]
        [InlineData("#12345", null)]
        [InlineData("#GGGGGG", null)]
        [InlineData("red", null)]
        [InlineData(null, null)]
        public void Normalize_accepts_rrggbb_with_or_without_the_hash(string? input, string? expected)
        {
            Assert.Equal(expected, ProfileColors.Normalize(input));
        }

        [Theory]
        [InlineData("#000000", true)]
        [InlineData("#3B82F6", true)]   // blue: white plug
        [InlineData("#EF4444", true)]   // red
        [InlineData("#22C55E", false)]  // green: black plug
        [InlineData("#F59E0B", false)]  // amber
        [InlineData("#06B6D4", false)]  // cyan
        [InlineData("#64748B", true)]   // slate
        [InlineData("#FFFFFF", false)]
        public void The_glyph_is_white_on_dark_colours_and_black_on_light_ones(string color, bool white)
        {
            Assert.Equal(white, ProfileColors.PrefersWhiteText(color));
        }

        [Fact]
        public void A_new_profile_takes_the_first_colour_not_in_use()
        {
            Assert.Equal(ProfileColors.Palette[0], ProfileColors.NextUnused([]));
            Assert.Equal(ProfileColors.Palette[2], ProfileColors.NextUnused([ProfileColors.Palette[0], ProfileColors.Palette[1].ToLowerInvariant()]));
            Assert.Contains(ProfileColors.NextUnused(ProfileColors.Palette), ProfileColors.Palette);
        }
    }
}
