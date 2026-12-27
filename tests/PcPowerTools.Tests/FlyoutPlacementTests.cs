using System.Windows;
using PcPowerTools.Services;
using Xunit;

namespace PcPowerTools.Tests
{
    /// <summary>Where the settings flyout opens: beside the main one, as G-Helper's extra settings do.</summary>
    public sealed class FlyoutPlacementTests
    {
        private static readonly Rect WorkArea = new(0, 0, 1920, 1032);

        [Fact]
        public void With_the_tray_bottom_right_it_opens_on_the_left_level_with_the_bottom()
        {
            var main = new Rect(1468, 500, 440, 520);

            Point at = FlyoutPlacement.Beside(WorkArea, main, new Size(440, 900));

            Assert.Equal(1468 - FlyoutPlacement.Gap - 440, at.X);
            Assert.Equal(1020 - 900, at.Y);
        }

        [Fact]
        public void With_the_tray_top_left_it_opens_on_the_right_level_with_the_top()
        {
            var main = new Rect(12, 60, 440, 520);

            Point at = FlyoutPlacement.Beside(WorkArea, main, new Size(440, 700));

            Assert.Equal(452 + FlyoutPlacement.Gap, at.X);
            Assert.Equal(60, at.Y);
        }

        [Fact]
        public void It_stays_inside_the_work_area()
        {
            var narrow = new Rect(0, 0, 800, 600);
            var main = new Rect(348, 70, 440, 518);

            Point at = FlyoutPlacement.Beside(narrow, main, new Size(440, 1000));

            Assert.Equal(0, at.X);
            Assert.Equal(0, at.Y);
        }
    }
}
