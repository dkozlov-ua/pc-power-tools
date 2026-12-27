using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PcPowerTools.Core;

namespace PcPowerTools.Services
{
    /// <summary>
    /// Draws the tray icon in a profile's colour: a rounded tile with an electrical plug, the plug
    /// white or black, whichever reads better on the colour. Drawn at run time (a profile can have
    /// any colour), at each size from the same geometry so the 16 px one stays sharp, and packed
    /// as an .ico of 32-bit DIBs, which System.Drawing.Icon (what the tray takes) reads.
    /// scripts\New-AppIcon.ps1 draws the app's own icon from the same geometry.
    /// </summary>
    internal static class TrayIconRenderer
    {
        /// <summary>
        /// The plug, on a 16-unit square: two prongs, a body rounded at the bottom, and the cable.
        /// Parts meet edge to edge; F1 (non-zero fill) so that any overlap would still fill.
        /// </summary>
        internal const string PlugPath = "F1 M 5.1,1.4 H 6.9 V 5.2 H 5.1 Z M 9.1,1.4 H 10.9 V 5.2 H 9.1 Z M 3.4,5.2 H 12.6 V 7.9 C 12.6,10.1 10.9,11.5 8.9,11.5 H 7.1 C 5.1,11.5 3.4,10.1 3.4,7.9 Z M 7.05,11.5 H 8.95 V 14.9 H 7.05 Z";

        private static readonly Geometry Plug = Freeze(Geometry.Parse(PlugPath));

        /// <summary>The icon at <paramref name="size"/> px (and the sizes around it, for the shell to pick from).</summary>
        public static System.Drawing.Icon CreateIcon(string? color, int size)
        {
            byte[] ico = RenderIco(color, [16, 20, 24, 32, 40, 48, 64, size]);
            using var stream = new MemoryStream(ico);
            return new System.Drawing.Icon(stream, size, size);
        }

        /// <summary>The tile at <paramref name="size"/> px, straight-alpha BGRA.</summary>
        public static BitmapSource Render(string? color, int size)
        {
            var (r, g, b) = ProfileColors.Parse(color);
            var fill = Freeze(new SolidColorBrush(Color.FromRgb(r, g, b)));
            var glyph = ProfileColors.PrefersWhiteText(color) ? Brushes.White : Brushes.Black;

            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                double radius = size * 0.22;
                dc.DrawRoundedRectangle(fill, null, new Rect(0, 0, size, size), radius, radius);
                dc.PushTransform(new ScaleTransform(size / 16.0, size / 16.0));
                dc.DrawGeometry(glyph, null, Plug);
                dc.Pop();
            }

            var target = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
            target.Render(visual);
            var straight = new FormatConvertedBitmap(target, PixelFormats.Bgra32, null, 0);
            straight.Freeze();
            return straight;
        }

        /// <summary>An .ico holding the tile at each of <paramref name="sizes"/>, as 32-bit DIBs.</summary>
        public static byte[] RenderIco(string? color, IEnumerable<int> sizes)
        {
            var images = new List<(int Size, byte[] Dib)>();
            var seen = new HashSet<int>();
            foreach (int size in sizes)
            {
                if (size is < 1 or > 255 || !seen.Add(size)) continue;
                images.Add((size, Dib(Render(color, size))));
            }

            using var ico = new MemoryStream();
            using var writer = new BinaryWriter(ico);
            writer.Write((ushort)0); // reserved
            writer.Write((ushort)1); // icon
            writer.Write((ushort)images.Count);
            int offset = 6 + 16 * images.Count;
            foreach (var (size, dib) in images)
            {
                writer.Write((byte)size);
                writer.Write((byte)size);
                writer.Write((byte)0);   // palette
                writer.Write((byte)0);   // reserved
                writer.Write((ushort)1); // planes
                writer.Write((ushort)32);
                writer.Write(dib.Length);
                writer.Write(offset);
                offset += dib.Length;
            }
            foreach (var (_, dib) in images) writer.Write(dib);
            writer.Flush();
            return ico.ToArray();
        }

        /// <summary>BITMAPINFOHEADER, the pixels bottom-up, and an empty AND mask (the alpha says it all).</summary>
        private static byte[] Dib(BitmapSource image)
        {
            int size = image.PixelWidth;
            int stride = size * 4;
            var pixels = new byte[stride * size];
            image.CopyPixels(pixels, stride, 0);
            int maskStride = (size + 31) / 32 * 4;

            using var dib = new MemoryStream();
            using var writer = new BinaryWriter(dib);
            writer.Write(40);           // biSize
            writer.Write(size);         // biWidth
            writer.Write(size * 2);     // biHeight: colour and mask
            writer.Write((ushort)1);    // biPlanes
            writer.Write((ushort)32);   // biBitCount
            writer.Write(0);            // BI_RGB
            writer.Write(stride * size + maskStride * size);
            writer.Write(0);
            writer.Write(0);
            writer.Write(0);
            writer.Write(0);
            for (int row = size - 1; row >= 0; row--) writer.Write(pixels, row * stride, stride);
            writer.Write(new byte[maskStride * size]);
            writer.Flush();
            return dib.ToArray();
        }

        private static T Freeze<T>(T freezable) where T : Freezable
        {
            freezable.Freeze();
            return freezable;
        }
    }
}
