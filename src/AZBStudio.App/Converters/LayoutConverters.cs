using Avalonia;
using Avalonia.Data.Converters;

namespace AZBStudio.App.Converters;

public static class LayoutConverters
{
    /// <summary>A number of pixels to a left-only margin (tree indent).</summary>
    public static readonly IValueConverter LeftMargin = new FuncValueConverter<double, Thickness>(left => new Thickness(left, 0, 0, 0));
}
