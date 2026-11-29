using Avalonia.Data.Converters;
using Avalonia.Media;

namespace AZBStudio.App.Converters;

public static class BrushConverters
{
    /// <summary>"#RRGGBB" to a brush; anything unparseable becomes transparent.</summary>
    public static readonly IValueConverter FromHex = new FuncValueConverter<string?, IBrush>(hex =>
        hex is not null && Color.TryParse(hex, out var color) ? new SolidColorBrush(color) : Brushes.Transparent);
}
