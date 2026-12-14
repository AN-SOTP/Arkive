using System.Globalization;
using System.Windows.Data;
using System.Windows;
using System.Windows.Media;

namespace Arkive.App;

public static class Navigation
{
    public static readonly DependencyProperty IconProperty =
        DependencyProperty.RegisterAttached("Icon", typeof(Geometry), typeof(Navigation));

    public static Geometry? GetIcon(DependencyObject target) => (Geometry?)target.GetValue(IconProperty);
    public static void SetIcon(DependencyObject target, Geometry value) => target.SetValue(IconProperty, value);

    public static readonly DependencyProperty CountProperty =
        DependencyProperty.RegisterAttached("Count", typeof(string), typeof(Navigation));

    public static string? GetCount(DependencyObject target) => (string?)target.GetValue(CountProperty);
    public static void SetCount(DependencyObject target, string value) => target.SetValue(CountProperty, value);
}

public sealed class ColumnCaptionConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string text ? text.ToUpper(culture) : value;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
