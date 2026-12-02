using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace costats.App;

/// <summary>
/// Converts progress bar value, maximum, and actual width to the indicator width.
/// </summary>
public sealed class ProgressWidthConverter : IMultiValueConverter
{
    public static ProgressWidthConverter Instance { get; } = new();

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 3 ||
            values[0] is not double value ||
            values[1] is not double maximum ||
            values[2] is not double actualWidth)
        {
            return 0.0;
        }

        if (maximum <= 0 || actualWidth <= 0)
        {
            return 0.0;
        }

        var ratio = Math.Clamp(value / maximum, 0, 1);
        return ratio * actualWidth;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>
/// Converts a string to Visibility (Collapsed if null or empty).
/// </summary>
public sealed class StringToVisibilityConverter : IValueConverter
{
    public static StringToVisibilityConverter Instance { get; } = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return string.IsNullOrWhiteSpace(value as string) ? Visibility.Collapsed : Visibility.Visible;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
