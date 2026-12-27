using System;
using System.Globalization;
using System.Windows.Data;

namespace PcPowerTools.Converters
{
    /// <summary>True for false, false for true: IsReadOnly from a "can edit".</summary>
    public sealed class NotConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
    }
}
