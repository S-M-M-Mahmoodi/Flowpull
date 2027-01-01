using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace Flowpull.App.Services;

/// <summary>
/// Resolves a WPF vector Geometry resource key dynamically for DataTemplate bindings.
/// </summary>
public sealed class ResourceKeyToGeometryConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is string key && Application.Current?.TryFindResource(key) is Geometry geo)
        {
            return geo;
        }

        return null;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Returns <see cref="Visibility.Collapsed"/> when a boolean is true (inverse of BooleanToVisibilityConverter).
/// </summary>
public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
