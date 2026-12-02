using System.Text.Json;
using System.Text.Json.Serialization;

namespace AZBStudio.Core.Filtering;

/// <summary>Each profile's <see cref="EntityViewFilter"/>.</summary>
public interface IViewFilterStore
{
    Task<EntityViewFilter> LoadAsync(Guid profileId, CancellationToken cancellationToken = default);

    Task SaveAsync(Guid profileId, EntityViewFilter filter, CancellationToken cancellationToken = default);

    /// <summary>Forgets the filter of a deleted profile.</summary>
    Task DeleteProfileAsync(Guid profileId, CancellationToken cancellationToken = default);
}

/// <summary>Keeps every profile's filter in one indented JSON file, written through a temp file.</summary>
public sealed class JsonViewFilterStore(string filePath) : IViewFilterStore, IDisposable
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly SemaphoreSlim _gate = new(1, 1);

    public string FilePath { get; } = filePath;

    public void Dispose() => _gate.Dispose();

    public async Task<EntityViewFilter> LoadAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var all = await ReadAsync(cancellationToken).ConfigureAwait(false);
            return all.GetValueOrDefault(profileId) ?? EntityViewFilter.Default;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task SaveAsync(Guid profileId, EntityViewFilter filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return UpdateAsync(all =>
        {
            if (filter.IsDefault)
            {
                all.Remove(profileId);
            }
            else
            {
                all[profileId] = filter;
            }
        }, cancellationToken);
    }

    public Task DeleteProfileAsync(Guid profileId, CancellationToken cancellationToken = default) =>
        UpdateAsync(all => all.Remove(profileId), cancellationToken);

    private async Task UpdateAsync(Action<Dictionary<Guid, EntityViewFilter>> change, CancellationToken cancellationToken)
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

    private async Task<Dictionary<Guid, EntityViewFilter>> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(FilePath))
        {
            return [];
        }

        try
        {
            await using var stream = File.OpenRead(FilePath);
            return await JsonSerializer.DeserializeAsync<Dictionary<Guid, EntityViewFilter>>(stream, Options, cancellationToken).ConfigureAwait(false) ?? [];
        }
        catch (JsonException)
        {
            // A damaged file shouldn't stop the app; keep it aside and start again with the default filter.
            File.Move(FilePath, FilePath + ".bad", overwrite: true);
            return [];
        }
    }
}

/// <summary>Filters held in memory, for tests and for when no store is configured.</summary>
public sealed class InMemoryViewFilterStore : IViewFilterStore
{
    private readonly Dictionary<Guid, EntityViewFilter> _all = [];

    public Task<EntityViewFilter> LoadAsync(Guid profileId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_all.GetValueOrDefault(profileId) ?? EntityViewFilter.Default);

    public Task SaveAsync(Guid profileId, EntityViewFilter filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        _all[profileId] = filter;
        return Task.CompletedTask;
    }

    public Task DeleteProfileAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        _all.Remove(profileId);
        return Task.CompletedTask;
    }
}
