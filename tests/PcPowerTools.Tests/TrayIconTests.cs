using System;
using System.IO;
using System.Linq;
using System.Windows.Media.Imaging;
using PcPowerTools.Core;
using PcPowerTools.Services;
using Xunit;

namespace PcPowerTools.Tests
{
    public sealed class TrayIconTests
    {
        [Fact]
        public void The_tile_is_the_profile_colour_with_a_contrasting_plug()
        {
            WpfTestHost.Run(() =>
            {
                BitmapSource tile = TrayIconRenderer.Render("#3B82F6", 32);
                byte[] pixels = Pixels(tile);

                // Near a corner, inside the rounding: the profile's colour, opaque (BGRA).
                Assert.Equal(new byte[] { 0xF6, 0x82, 0x3B, 0xFF }, Pixel(pixels, 32, 16, 2));
                // The corner itself is rounded away.
                Assert.Equal(0, Pixel(pixels, 32, 0, 0)[3]);
                // The plug's body (8, 8 on the 16-unit square): white on blue.
                Assert.Equal(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF }, Pixel(pixels, 32, 16, 16));
                // Between the prongs (8, 3): the tile shows through, so they read as two.
                Assert.Equal(new byte[] { 0xF6, 0x82, 0x3B, 0xFF }, Pixel(pixels, 32, 16, 6));
                // A prong (6, 3) and the cable (8, 14).
                Assert.Equal(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF }, Pixel(pixels, 32, 12, 6));
                Assert.Equal(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF }, Pixel(pixels, 32, 16, 28));
            });
        }

        [Fact]
        public void A_light_colour_gets_a_black_plug()
        {
            WpfTestHost.Run(() =>
            {
                byte[] pixels = Pixels(TrayIconRenderer.Render("#22C55E", 32));
                Assert.Equal(new byte[] { 0, 0, 0, 0xFF }, Pixel(pixels, 32, 16, 16));
            });
        }

        [Fact]
        public void The_ico_holds_each_size_and_loads_as_an_icon()
        {
            WpfTestHost.Run(() =>
            {
                byte[] ico = TrayIconRenderer.RenderIco("#EF4444", [16, 24, 32, 24]);

                Assert.Equal(3, BitConverter.ToUInt16(ico, 4));
                Assert.Equal(new[] { 16, 24, 32 }, Enumerable.Range(0, 3).Select(i => (int)ico[6 + 16 * i]));

                using System.Drawing.Icon icon = TrayIconRenderer.CreateIcon("#EF4444", 24);
                Assert.Equal(24, icon.Width);
                using System.Drawing.Bitmap bitmap = icon.ToBitmap();
                System.Drawing.Color corner = bitmap.GetPixel(12, 1);
                Assert.Equal((0xEF, 0x44, 0x44), (corner.R, corner.G, corner.B));
            });
        }

        [Fact]
        public void The_icon_follows_the_active_profile_and_the_menu_lists_every_profile()
        {
            WpfTestHost.Run(() =>
            {
                string? chosen = null;
                using var tray = new TrayIcon(() => { }, () => { }, id => chosen = id, () => { });
                Assert.Equal(ProfileColors.NoProfile, tray.ShownColor);

                var settings = new AppSettings
                {
                    Profiles = [new() { Id = "a", Name = "Quiet", Color = "#22C55E" }, new() { Id = "b", Name = "Turbo", Color = "#EF4444" }],
                    ActiveProfileId = "b",
                };
                tray.Update(settings);

                Assert.Equal("#EF4444", tray.ShownColor);
                Assert.Equal("PC power tools · Turbo", tray.Icon.ToolTipText);
                var items = tray.Icon.ContextMenu.Items.OfType<System.Windows.Controls.MenuItem>().ToList();
                Assert.Equal(["Open PC power tools", "Quiet", "Turbo", "Exit"], items.Select(i => (string)i.Header));
                Assert.True(items[2].IsChecked);
                items[1].RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
                Assert.Equal("a", chosen);
            });
        }

        private static byte[] Pixels(BitmapSource bitmap)
        {
            var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
            bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
            return pixels;
        }

        private static byte[] Pixel(byte[] pixels, int width, int x, int y) => pixels.AsSpan((y * width + x) * 4, 4).ToArray();
    }
}
