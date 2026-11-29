using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace AZBStudio.App.Converters;

public static class LayoutConverters
{
    /// <summary>A number of pixels to a left-only margin (tree indent).</summary>
    public static readonly IValueConverter LeftMargin = new FuncValueConverter<double, Thickness>(left => new Thickness(left, 0, 0, 0));

    /// <summary>Path data ("M0,1 L2,3") to a geometry, for sparklines; empty text draws nothing.</summary>
    public static readonly IValueConverter PathData = new FuncValueConverter<string?, Geometry?>(data =>
        string.IsNullOrEmpty(data) ? null : StreamGeometry.Parse(data));
}
