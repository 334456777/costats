using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace costats.App;

/// <summary>
/// Attached properties that draw a pace tick on a usage <see cref="System.Windows.Controls.ProgressBar"/>:
/// the share of the quota that would be used by now if usage were spread evenly across the window.
/// <see cref="Position"/> is a 0–1 fraction; <see cref="double.NaN"/> (the default) hides the tick.
/// <see cref="Tone"/> is a <see cref="ViewModels.PaceStyle"/> value that picks the tick color.
/// </summary>
public static class PaceMarker
{
    public static readonly DependencyProperty PositionProperty = DependencyProperty.RegisterAttached(
        "Position", typeof(double), typeof(PaceMarker), new FrameworkPropertyMetadata(double.NaN));

    public static readonly DependencyProperty ToneProperty = DependencyProperty.RegisterAttached(
        "Tone", typeof(string), typeof(PaceMarker), new FrameworkPropertyMetadata(ViewModels.PaceStyle.Neutral));

    public static double GetPosition(DependencyObject element) => (double)element.GetValue(PositionProperty);

    public static void SetPosition(DependencyObject element, double value) => element.SetValue(PositionProperty, value);

    public static string GetTone(DependencyObject element) => (string)element.GetValue(ToneProperty);

    public static void SetTone(DependencyObject element, string value) => element.SetValue(ToneProperty, value);
}

/// <summary>
/// Positions the pace tick: (position fraction, track width, tick width) → left margin.
/// The tick is centred on the expected point and kept inside the track.
/// </summary>
public sealed class PaceMarkerOffsetConverter : IMultiValueConverter
{
    public static PaceMarkerOffsetConverter Instance { get; } = new();

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 3
            || values[0] is not double position || double.IsNaN(position)
            || values[1] is not double width || width <= 0
            || values[2] is not double tick)
        {
            return new Thickness(0);
        }

        var left = Math.Clamp(position, 0, 1) * width - tick / 2;
        return new Thickness(Math.Clamp(left, 0, Math.Max(0, width - tick)), 0, 0, 0);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Hides the pace tick when there is no pace (NaN position).</summary>
public sealed class PaceMarkerVisibilityConverter : IValueConverter
{
    public static PaceMarkerVisibilityConverter Instance { get; } = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is double position && !double.IsNaN(position) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
