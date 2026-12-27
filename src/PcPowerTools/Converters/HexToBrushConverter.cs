using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using PcPowerTools.Core;

namespace PcPowerTools.Converters
{
    /// <summary>A profile's #RRGGBB as a brush; with the parameter "Text", black or white, whichever reads on it.</summary>
    public sealed class HexToBrushConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            string? hex = value as string;
            if (parameter is "Text") return ProfileColors.PrefersWhiteText(hex) ? Brushes.White : Brushes.Black;
            var (r, g, b) = ProfileColors.Parse(hex);
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
