using System.Globalization;

namespace AZBStudio.Core.Messaging;

/// <summary>
/// An application property's value as text with its type, for files: JSON alone can't tell a long from an int, or a
/// Guid from a string, and a message sent again needs the type its producer used.
/// </summary>
internal sealed record TypedValue(string Type, string? Value)
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static TypedValue From(object? value) => value switch
    {
        null => new("Null", null),
        DateTimeOffset d => new(nameof(DateTimeOffset), d.ToString("O", Inv)),
        DateTime d => new(nameof(DateTime), d.ToString("O", Inv)),
        TimeSpan t => new(nameof(TimeSpan), t.ToString("c", Inv)),
        double d => new(nameof(Double), d.ToString("R", Inv)),
        float f => new(nameof(Single), f.ToString("R", Inv)),
        byte[] b => new("Bytes", Convert.ToBase64String(b)),
        Uri u => new(nameof(Uri), u.OriginalString),
        _ => new(value.GetType().Name, Convert.ToString(value, Inv)),
    };

    /// <summary>The value with its type back. Throws when the text isn't a value of that type.</summary>
    public object? ToValue() => Value is null ? null : Type switch
    {
        nameof(Boolean) => bool.Parse(Value),
        nameof(Byte) => byte.Parse(Value, Inv),
        nameof(SByte) => sbyte.Parse(Value, Inv),
        nameof(Int16) => short.Parse(Value, Inv),
        nameof(UInt16) => ushort.Parse(Value, Inv),
        nameof(Int32) => int.Parse(Value, Inv),
        nameof(UInt32) => uint.Parse(Value, Inv),
        nameof(Int64) => long.Parse(Value, Inv),
        nameof(UInt64) => ulong.Parse(Value, Inv),
        nameof(Single) => float.Parse(Value, Inv),
        nameof(Double) => double.Parse(Value, Inv),
        nameof(Decimal) => decimal.Parse(Value, Inv),
        nameof(Char) when Value.Length == 1 => Value[0],
        nameof(Guid) => Guid.Parse(Value),
        nameof(DateTime) => DateTime.Parse(Value, Inv, DateTimeStyles.RoundtripKind),
        nameof(DateTimeOffset) => DateTimeOffset.Parse(Value, Inv, DateTimeStyles.RoundtripKind),
        nameof(TimeSpan) => TimeSpan.ParseExact(Value, "c", Inv),
        nameof(Uri) => new Uri(Value, UriKind.RelativeOrAbsolute),
        "Bytes" => Convert.FromBase64String(Value),
        _ => Value,
    };
}
