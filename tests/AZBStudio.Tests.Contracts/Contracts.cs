using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace Sample.Contracts;

public enum OrderPriority
{
    Normal,
    Rush,
}

/// <summary>A MassTransit-style interface contract.</summary>
public interface OrderSubmitted
{
    Guid OrderId { get; }

    DateTimeOffset SubmittedAt { get; }

    string CustomerNumber { get; }

    decimal Total { get; }

    OrderPriority Priority { get; }

    IReadOnlyList<OrderLine> Lines { get; }
}

public interface OrderEvent
{
    Guid OrderId { get; }
}

public interface OrderCancelled : OrderEvent
{
    string Reason { get; }
}

public sealed record OrderLine(string Sku, int Quantity, decimal Price);

public sealed record PaymentCaptured
{
    public Guid OrderId { get; init; }

    public decimal Amount { get; init; }

    [JsonPropertyName("ccy")]
    public string Currency { get; init; } = "EUR";

    [JsonIgnore]
    public string? InternalNote { get; init; }

    public int? Attempts { get; init; }

    public Dictionary<string, string> Tags { get; init; } = [];

    public BillingAddress? Billing { get; init; }
}

public sealed record BillingAddress(string Street, string City);

public sealed class TreeNode
{
    public string Name { get; set; } = string.Empty;

    public TreeNode? Parent { get; set; }
}

public static class Shipping
{
    public sealed record ShipmentDispatched(Guid ShipmentId, string Carrier);
}

public sealed record Envelope<T>(T Value);

public static class NotAMessage
{
    public static string Name => "static";
}

/// <summary>Sets a flag if its code ever runs.</summary>
public sealed class Tripwire
{
    public const string Variable = "AZBSTUDIO_CONTRACTS_CODE_RAN";

    static Tripwire() => Environment.SetEnvironmentVariable(Variable, "static constructor");

    public string Name { get; set; } = Trip();

    private static string Trip()
    {
        Environment.SetEnvironmentVariable(Variable, "property initializer");
        return string.Empty;
    }
}

internal static class Startup
{
    [ModuleInitializer]
    internal static void Run() => Environment.SetEnvironmentVariable(Tripwire.Variable, "module initializer");
}
