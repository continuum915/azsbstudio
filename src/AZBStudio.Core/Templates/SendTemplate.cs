using System.Text.Json;
using System.Text.Json.Serialization;

namespace AZBStudio.Core.Templates;

/// <summary>A property in a saved template, kept as typed.</summary>
public sealed record TemplateProperty(string Name, string Value);

/// <summary>
/// A named message saved from "Routing &amp; send": everything in the send panel, so applying it puts the panel
/// back exactly as it was. Templates belong to one profile and one send target.
/// </summary>
public sealed record SendTemplate
{
    public required string Name { get; init; }

    public bool IsJsonMode { get; init; }

    /// <summary>The "Paste JSON" text, when <see cref="IsJsonMode"/>.</summary>
    public string? Json { get; init; }

    public string? Subject { get; init; }

    public string? CorrelationId { get; init; }

    public string? SessionId { get; init; }

    public string? ContentType { get; init; }

    public IReadOnlyList<TemplateProperty> Properties { get; init; } = [];

    public bool IsMassTransit { get; init; }

    public string? MessageType { get; init; }

    public string Body { get; init; } = string.Empty;

    public DateTimeOffset SavedAt { get; init; }

    /// <summary>The template the send panel loads by itself when it opens for this target. At most one per target.</summary>
    public bool IsDefault { get; init; }

    /// <summary>The name as the picker shows it.</summary>
    [JsonIgnore]
    public string DisplayName => IsDefault ? $"{Name} (default)" : Name;
}

/// <summary>Saved send templates, per profile and send target.</summary>
public interface ISendTemplateStore
{
    Task<IReadOnlyList<SendTemplate>> LoadAsync(Guid profileId, string target, CancellationToken cancellationToken = default);

    /// <summary>Adds the template, replacing one with the same name (case-insensitive).</summary>
    Task SaveAsync(Guid profileId, string target, SendTemplate saved, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid profileId, string target, string name, CancellationToken cancellationToken = default);

    /// <summary>Makes the named template this target's default and clears the flag on the others; null clears it everywhere.</summary>
    Task SetDefaultAsync(Guid profileId, string target, string? name, CancellationToken cancellationToken = default);

    /// <summary>Forgets every template of a deleted profile.</summary>
    Task DeleteProfileAsync(Guid profileId, CancellationToken cancellationToken = default);
}

/// <summary>Keeps every template in one indented JSON file, written through a temp file.</summary>
public sealed class JsonSendTemplateStore(string filePath) : ISendTemplateStore, IDisposable
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly SemaphoreSlim _gate = new(1, 1);

    public string FilePath { get; } = filePath;

    public void Dispose() => _gate.Dispose();

    public async Task<IReadOnlyList<SendTemplate>> LoadAsync(Guid profileId, string target, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var all = await ReadAsync(cancellationToken).ConfigureAwait(false);
            return all.Where(e => e.ProfileId == profileId && e.Target == target)
                .Select(e => e.Template)
                .OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task SaveAsync(Guid profileId, string target, SendTemplate saved, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(saved);
        return UpdateAsync(all =>
        {
            all.RemoveAll(e => e.ProfileId == profileId && e.Target == target && string.Equals(e.Template.Name, saved.Name, StringComparison.OrdinalIgnoreCase));
            all.Add(new Entry(profileId, target, saved));
        }, cancellationToken);
    }

    public Task DeleteAsync(Guid profileId, string target, string name, CancellationToken cancellationToken = default) =>
        UpdateAsync(all => all.RemoveAll(e => e.ProfileId == profileId && e.Target == target && string.Equals(e.Template.Name, name, StringComparison.OrdinalIgnoreCase)), cancellationToken);

    public Task DeleteProfileAsync(Guid profileId, CancellationToken cancellationToken = default) =>
        UpdateAsync(all => all.RemoveAll(e => e.ProfileId == profileId), cancellationToken);

    public Task SetDefaultAsync(Guid profileId, string target, string? name, CancellationToken cancellationToken = default) =>
        UpdateAsync(all =>
        {
            for (var i = 0; i < all.Count; i++)
            {
                if (all[i].ProfileId == profileId && all[i].Target == target)
                {
                    var isDefault = name is not null && string.Equals(all[i].Template.Name, name, StringComparison.OrdinalIgnoreCase);
                    if (all[i].Template.IsDefault != isDefault)
                    {
                        all[i] = all[i] with { Template = all[i].Template with { IsDefault = isDefault } };
                    }
                }
            }
        }, cancellationToken);

    private async Task UpdateAsync(Action<List<Entry>> change, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var all = await ReadAsync(cancellationToken).ConfigureAwait(false);
            change(all);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
            var temp = FilePath + ".tmp";
            await using (var stream = File.Create(temp))
            {
                await JsonSerializer.SerializeAsync(stream, all, Options, cancellationToken).ConfigureAwait(false);
            }

            File.Move(temp, FilePath, overwrite: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<List<Entry>> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(FilePath))
        {
            return [];
        }

        try
        {
            await using var stream = File.OpenRead(FilePath);
            return await JsonSerializer.DeserializeAsync<List<Entry>>(stream, Options, cancellationToken).ConfigureAwait(false) ?? [];
        }
        catch (JsonException)
        {
            // A damaged file shouldn't stop sending; keep it aside and start again.
            File.Move(FilePath, FilePath + ".bad", overwrite: true);
            return [];
        }
    }

    private sealed record Entry(Guid ProfileId, string Target, SendTemplate Template);
}

/// <summary>Templates held in memory, for tests and for when no store is configured.</summary>
public sealed class InMemorySendTemplateStore : ISendTemplateStore
{
    private readonly List<(Guid Profile, string Target, SendTemplate Template)> _all = [];

    public Task<IReadOnlyList<SendTemplate>> LoadAsync(Guid profileId, string target, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SendTemplate>>([.. _all.Where(e => e.Profile == profileId && e.Target == target).Select(e => e.Template).OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)]);

    public Task SaveAsync(Guid profileId, string target, SendTemplate saved, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(saved);
        _all.RemoveAll(e => e.Profile == profileId && e.Target == target && string.Equals(e.Template.Name, saved.Name, StringComparison.OrdinalIgnoreCase));
        _all.Add((profileId, target, saved));
        return Task.CompletedTask;
    }

    public Task DeleteAsync(Guid profileId, string target, string name, CancellationToken cancellationToken = default)
    {
        _all.RemoveAll(e => e.Profile == profileId && e.Target == target && string.Equals(e.Template.Name, name, StringComparison.OrdinalIgnoreCase));
        return Task.CompletedTask;
    }

    public Task DeleteProfileAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        _all.RemoveAll(e => e.Profile == profileId);
        return Task.CompletedTask;
    }

    public Task SetDefaultAsync(Guid profileId, string target, string? name, CancellationToken cancellationToken = default)
    {
        for (var i = 0; i < _all.Count; i++)
        {
            if (_all[i].Profile == profileId && _all[i].Target == target)
            {
                var isDefault = name is not null && string.Equals(_all[i].Template.Name, name, StringComparison.OrdinalIgnoreCase);
                _all[i] = _all[i] with { Template = _all[i].Template with { IsDefault = isDefault } };
            }
        }

        return Task.CompletedTask;
    }
}
