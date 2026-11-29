using System.Text.Json;
using AZBStudio.Core.MassTransit;

namespace AZBStudio.Tests;

public sealed class ContractsInspectorTests
{
    private const string Tripwire = "AZBSTUDIO_CONTRACTS_CODE_RAN";

    /// <summary>The sample contracts DLL, copied next to the tests by the project reference.</summary>
    internal static string ContractsPath => Path.Combine(AppContext.BaseDirectory, "AZBStudio.Tests.Contracts.dll");

    private static readonly DateTimeOffset Time = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private static ContractsScanResult Scan() => ContractsInspector.Inspect(ContractsPath, Time);

    private static JsonElement Template(ContractsScanResult result, string shortName) =>
        JsonDocument.Parse(result.Types.Single(t => t.Urn.ShortName == shortName).Template).RootElement;

    [Fact]
    public void Lists_message_types_with_masstransit_urns()
    {
        var result = Scan();

        Assert.Equal(
        [
            "urn:message:Sample.Contracts:BillingAddress",
            "urn:message:Sample.Contracts:OrderCancelled",
            "urn:message:Sample.Contracts:OrderEvent",
            "urn:message:Sample.Contracts:OrderLine",
            "urn:message:Sample.Contracts:OrderSubmitted",
            "urn:message:Sample.Contracts:PaymentCaptured",
            "urn:message:Sample.Contracts:Shipping+ShipmentDispatched",
            "urn:message:Sample.Contracts:TreeNode",
            "urn:message:Sample.Contracts:Tripwire",
        ], result.Types.Select(t => t.Urn.Value).Order(StringComparer.Ordinal));
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Builds_camel_case_skeletons()
    {
        var result = Scan();

        var submitted = Template(result, "OrderSubmitted");
        Assert.Equal(Guid.Empty.ToString(), submitted.GetProperty("orderId").GetString());
        Assert.Equal("2026-11-29T12:00:00Z", submitted.GetProperty("submittedAt").GetString());
        Assert.Equal(string.Empty, submitted.GetProperty("customerNumber").GetString());
        Assert.Equal(0, submitted.GetProperty("total").GetDecimal());
        Assert.Equal("Normal", submitted.GetProperty("priority").GetString());
        var line = Assert.Single(submitted.GetProperty("lines").EnumerateArray());
        Assert.Equal(["sku", "quantity", "price"], line.EnumerateObject().Select(p => p.Name));

        var payment = Template(result, "PaymentCaptured");
        Assert.Equal(["orderId", "amount", "ccy", "attempts", "tags", "billing"], payment.EnumerateObject().Select(p => p.Name));
        Assert.Equal(JsonValueKind.Number, payment.GetProperty("attempts").ValueKind);
        Assert.Equal(JsonValueKind.Object, payment.GetProperty("tags").ValueKind);
        Assert.Equal("", payment.GetProperty("billing").GetProperty("city").GetString());

        // Interfaces include inherited properties.
        Assert.Equal(["reason", "orderId"], Template(result, "OrderCancelled").EnumerateObject().Select(p => p.Name));

        // A self-referencing type stops instead of recursing forever.
        Assert.Equal(JsonValueKind.Null, Template(result, "TreeNode").GetProperty("parent").ValueKind);
    }

    [Fact]
    public void Never_runs_code_from_the_dll()
    {
        Environment.SetEnvironmentVariable(Tripwire, null);

        var result = Scan();

        Assert.Contains(result.Types, t => t.Urn.ShortName == "Tripwire");
        Assert.Null(Environment.GetEnvironmentVariable(Tripwire));
        Assert.DoesNotContain(AppDomain.CurrentDomain.GetAssemblies(), a => a.GetName().Name == "AZBStudio.Tests.Contracts");
    }

    [Fact]
    public void Explains_files_that_arent_assemblies()
    {
        var file = Path.Combine(Path.GetTempPath(), $"azbstudio-{Guid.NewGuid():N}.dll");
        File.WriteAllText(file, "not an assembly");
        try
        {
            var ex = Assert.Throws<InvalidOperationException>(() => ContractsInspector.Inspect(file));
            Assert.Contains("isn't a .NET assembly", ex.Message, StringComparison.Ordinal);
            Assert.Throws<FileNotFoundException>(() => ContractsInspector.Inspect(file + ".missing"));
        }
        finally
        {
            File.Delete(file);
        }
    }
}
