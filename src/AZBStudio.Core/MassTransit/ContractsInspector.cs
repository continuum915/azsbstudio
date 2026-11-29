using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AZBStudio.Core.MassTransit;

/// <summary>A message type found in a contracts assembly, with a JSON skeleton of its properties.</summary>
public sealed record ContractType(MessageUrn Urn, string FullName, string Template);

public sealed record ContractsScanResult(string AssemblyPath, IReadOnlyList<ContractType> Types, IReadOnlyList<string> Warnings);

/// <summary>
/// Lists the message types in a contracts DLL and builds a JSON skeleton for each.
/// The assembly is opened with <see cref="MetadataLoadContext"/>, which reads metadata only: no code from the
/// DLL (static constructors, property getters, module initialisers) is ever loaded for execution or run.
/// </summary>
public static class ContractsInspector
{
    private const int MaxDepth = 6;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private static readonly HashSet<string> Collections = new(StringComparer.Ordinal)
    {
        "System.Collections.Generic.IEnumerable`1",
        "System.Collections.Generic.ICollection`1",
        "System.Collections.Generic.IList`1",
        "System.Collections.Generic.IReadOnlyCollection`1",
        "System.Collections.Generic.IReadOnlyList`1",
        "System.Collections.Generic.List`1",
        "System.Collections.Generic.HashSet`1",
        "System.Collections.Generic.ISet`1",
        "System.Collections.Generic.IReadOnlySet`1",
        "System.Collections.Immutable.ImmutableArray`1",
        "System.Collections.Immutable.ImmutableList`1",
        "System.Collections.Immutable.IImmutableList`1",
        "System.Collections.ObjectModel.Collection`1",
        "System.Collections.ObjectModel.ReadOnlyCollection`1",
    };

    private static readonly HashSet<string> Dictionaries = new(StringComparer.Ordinal)
    {
        "System.Collections.Generic.IDictionary`2",
        "System.Collections.Generic.IReadOnlyDictionary`2",
        "System.Collections.Generic.Dictionary`2",
        "System.Collections.Immutable.ImmutableDictionary`2",
        "System.Collections.Immutable.IImmutableDictionary`2",
    };

    /// <summary>Inspects an assembly file. Dependencies are resolved from its folder and the .NET runtime folder.</summary>
    public static ContractsScanResult Inspect(string assemblyPath, DateTimeOffset? sampleTime = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assemblyPath);
        var full = Path.GetFullPath(assemblyPath);
        if (!File.Exists(full))
        {
            throw new FileNotFoundException($"{full} doesn't exist.", full);
        }

        var time = (sampleTime ?? DateTimeOffset.UtcNow).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        // Runtime assemblies first, so the contracts folder can't shadow System.Private.CoreLib.
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(RuntimeEnvironment.GetRuntimeDirectory(), "*.dll"))
        {
            paths.TryAdd(Path.GetFileNameWithoutExtension(file), file);
        }

        var folder = Path.GetDirectoryName(full)!;
        foreach (var file in Directory.EnumerateFiles(folder, "*.dll"))
        {
            paths.TryAdd(Path.GetFileNameWithoutExtension(file), file);
        }

        paths[Path.GetFileNameWithoutExtension(full)] = full;

        using var context = new MetadataLoadContext(new PathAssemblyResolver(paths.Values));
        Assembly assembly;
        try
        {
            assembly = context.LoadFromAssemblyPath(full);
        }
        catch (BadImageFormatException ex)
        {
            throw new InvalidOperationException($"{Path.GetFileName(full)} isn't a .NET assembly.", ex);
        }

        var warnings = new List<string>();
        Type[] types;
        try
        {
            types = assembly.GetExportedTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = [.. ex.Types.OfType<Type>().Where(t => t.IsVisible)];
            warnings.Add("Some types couldn't be read because their dependencies aren't in the same folder as the DLL.");
        }
        catch (FileNotFoundException ex)
        {
            throw new InvalidOperationException($"A dependency of {Path.GetFileName(full)} is missing: {ex.FileName}. Point at the DLL in a build output folder that has its dependencies.", ex);
        }

        var found = new List<ContractType>();
        var skipped = 0;
        foreach (var type in types.OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            try
            {
                if (!IsMessageType(type))
                {
                    continue;
                }

                var template = Skeleton(type, time, 0, []) ?? new JsonObject();
                found.Add(new ContractType(MessageUrn.ForType(type.Namespace, NestedName(type)), type.FullName!, template.ToJsonString(Indented)));
            }
            catch (Exception ex) when (ex is FileNotFoundException or TypeLoadException or NotSupportedException)
            {
                skipped++;
            }
        }

        if (skipped > 0)
        {
            warnings.Add($"{skipped} {(skipped == 1 ? "type was" : "types were")} skipped because {(skipped == 1 ? "it uses" : "they use")} types from a DLL that isn't in the same folder.");
        }

        return new ContractsScanResult(full, found, warnings);
    }

    /// <summary>Public classes, records, structs and interfaces that could be messages.</summary>
    internal static bool IsMessageType(Type type)
    {
        if (!type.IsVisible || type.IsGenericTypeDefinition || type.ContainsGenericParameters || type.IsEnum
            || type.IsPrimitive || type.Name.Contains('<', StringComparison.Ordinal))
        {
            return false;
        }

        if (type.IsAbstract && type.IsSealed)
        {
            return false; // static class
        }

        var ns = type.Namespace ?? string.Empty;
        if (ns.StartsWith("System", StringComparison.Ordinal) || ns.StartsWith("Microsoft", StringComparison.Ordinal) || ns.StartsWith("MassTransit", StringComparison.Ordinal))
        {
            return false;
        }

        for (var b = type.BaseType; b is not null; b = b.BaseType)
        {
            if (b.FullName is "System.Delegate" or "System.MulticastDelegate" or "System.Attribute" or "System.Exception"
                || (b.Namespace?.StartsWith("MassTransit", StringComparison.Ordinal) ?? false))
            {
                return false;
            }
        }

        // Consumers, sagas and state machines implement MassTransit interfaces; messages don't need to.
        if (type.GetInterfaces().Any(i => i.Namespace?.StartsWith("MassTransit", StringComparison.Ordinal) == true))
        {
            return false;
        }

        return type.IsInterface || Properties(type).Any();
    }

    /// <summary>"Outer+Inner" for nested types, as MassTransit writes them in URNs.</summary>
    private static string NestedName(Type type) => type.DeclaringType is { } outer ? $"{NestedName(outer)}+{type.Name}" : type.Name;

    private static IEnumerable<PropertyInfo> Properties(Type type)
    {
        IEnumerable<PropertyInfo> props = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        if (type.IsInterface)
        {
            props = props.Concat(type.GetInterfaces().SelectMany(i => i.GetProperties(BindingFlags.Public | BindingFlags.Instance)));
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in props)
        {
            if (p.GetIndexParameters().Length == 0 && p.GetMethod is { IsPublic: true } && seen.Add(p.Name) && !HasAttribute(p, "System.Text.Json.Serialization.JsonIgnoreAttribute"))
            {
                yield return p;
            }
        }
    }

    private static bool HasAttribute(MemberInfo member, string fullName) =>
        member.CustomAttributes.Any(a => a.AttributeType.FullName == fullName);

    private static string JsonName(PropertyInfo p)
    {
        var named = p.CustomAttributes.FirstOrDefault(a => a.AttributeType.FullName == "System.Text.Json.Serialization.JsonPropertyNameAttribute");
        if (named?.ConstructorArguments is [{ Value: string name }])
        {
            return name;
        }

        return JsonNamingPolicy.CamelCase.ConvertName(p.Name);
    }

    private static JsonNode? Skeleton(Type type, string time, int depth, HashSet<string> visiting)
    {
        if (type.IsGenericType && type.GetGenericTypeDefinition().FullName == "System.Nullable`1")
        {
            type = type.GetGenericArguments()[0];
        }

        if (type.IsEnum)
        {
            var first = type.GetFields(BindingFlags.Public | BindingFlags.Static).FirstOrDefault();
            return first is null ? JsonValue.Create(0) : JsonValue.Create(first.Name);
        }

        switch (type.FullName)
        {
            case "System.String" or "System.Char" or "System.Uri":
                return JsonValue.Create(string.Empty);
            case "System.Guid":
                return JsonValue.Create(Guid.Empty.ToString());
            case "System.Boolean":
                return JsonValue.Create(false);
            case "System.Byte" or "System.SByte" or "System.Int16" or "System.UInt16" or "System.Int32" or "System.UInt32"
                or "System.Int64" or "System.UInt64" or "System.Single" or "System.Double" or "System.Decimal":
                return JsonValue.Create(0);
            case "System.DateTime" or "System.DateTimeOffset":
                return JsonValue.Create(time);
            case "System.DateOnly":
                return JsonValue.Create(time[..10]);
            case "System.TimeOnly" or "System.TimeSpan":
                return JsonValue.Create("00:00:00");
            case "System.Byte[]":
                return JsonValue.Create(string.Empty);
            case "System.Object":
                return new JsonObject();
        }

        if (type.IsArray)
        {
            return depth >= MaxDepth ? new JsonArray() : new JsonArray(Skeleton(type.GetElementType()!, time, depth + 1, visiting));
        }

        if (type.IsGenericType)
        {
            var definition = type.GetGenericTypeDefinition().FullName ?? string.Empty;
            if (Dictionaries.Contains(definition))
            {
                return new JsonObject();
            }

            if (Collections.Contains(definition))
            {
                return depth >= MaxDepth ? new JsonArray() : new JsonArray(Skeleton(type.GetGenericArguments()[0], time, depth + 1, visiting));
            }
        }

        if (type.Namespace?.StartsWith("System", StringComparison.Ordinal) == true)
        {
            return null;
        }

        // A nested message type: recurse, stopping at cycles and at the depth limit.
        var key = type.FullName ?? type.Name;
        if (depth >= MaxDepth || !visiting.Add(key))
        {
            return null;
        }

        try
        {
            var obj = new JsonObject();
            foreach (var p in Properties(type))
            {
                obj[JsonName(p)] = Skeleton(p.PropertyType, time, depth + 1, visiting);
            }

            return obj;
        }
        finally
        {
            visiting.Remove(key);
        }
    }
}
