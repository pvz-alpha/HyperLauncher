using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Markup.Xaml;
using Avalonia.Media;

namespace HyperLauncher.Views.Panels;

public partial class DashboardStatTile : UserControl
{
    public DashboardStatTile()
    {
        InitializeComponent();
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);
}

public static class ThemeIcons
{

    public static readonly IValueConverter Geometry = new ResourceConverter(ResourceKind.Geometry, asBool: false);

    public static readonly IValueConverter Image = new ResourceConverter(ResourceKind.Image, asBool: false);

    public static readonly IValueConverter Brush = new ResourceConverter(ResourceKind.Brush, asBool: false);

    public static readonly IValueConverter HasGeometry = new ResourceConverter(ResourceKind.Geometry, asBool: true);

    public static readonly IValueConverter HasImage = new ResourceConverter(ResourceKind.Image, asBool: true);

    public static readonly IValueConverter HasBrush = new ResourceConverter(ResourceKind.Brush, asBool: true);

    private enum ResourceKind
    {
        Geometry,
        Image,
        Brush,
    }

    private sealed class ResourceConverter(ResourceKind kind, bool asBool) : IValueConverter
    {
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            var resolved = Resolve(value as string, kind);
            return asBool ? resolved is not null : resolved;
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            throw new NotSupportedException("资源键只支持单向转换。");

        private static object? Resolve(string? key, ResourceKind kind)
        {
            if (string.IsNullOrEmpty(key) ||
                Application.Current is not { } app ||
                !app.TryFindResource(key, out var resource))
            {
                return null;
            }

            return kind switch
            {
                ResourceKind.Geometry => resource as Geometry,
                ResourceKind.Image => resource as IImage,
                ResourceKind.Brush => resource as IBrush,
                _ => null,
            };
        }
    }
}
