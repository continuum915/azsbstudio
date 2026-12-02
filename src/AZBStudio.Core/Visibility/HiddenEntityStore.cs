using System.Text.Json;

namespace AZBStudio.Core.Visibility;

/// <summary>Each profile's <see cref="HiddenEntityRules"/>.</summary>
public interface IHiddenEntityStore
{
    Task<HiddenEntityRules> LoadAsync(Guid profileId, CancellationToken cancellationToken = default);

    Task SaveAsync(Guid profileId, HiddenEntityRules rules, CancellationToken cancellationToken = default);

    /// <summary>Forgets the rules of a deleted profile.</summary>
    Task DeleteProfileAsync(Guid profileId, CancellationToken cancellationToken = default);
}

/// <summary>Keeps every profile's rules in one indented JSON file, written through a temp file.</summary>
public sealed class JsonHiddenEntityStore(string filePath) : IHiddenEntityStore, IDisposable
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly SemaphoreSlim _gate = new(1, 1);

    public string FilePath { get; } = filePath;

    public void Dispose() => _gate.Dispose();

    public async Task<HiddenEntityRules> LoadAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var all = await ReadAsync(cancellationToken).ConfigureAwait(false);
            return all.GetValueOrDefault(profileId) ?? HiddenEntityRules.None;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task SaveAsync(Guid profileId, HiddenEntityRules rules, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return UpdateAsync(all =>
        {
            if (rules.IsEmpty)
            {
                all.Remove(profileId);
            }
            else
            {
                all[profileId] = rules;
            }
        }, cancellationToken);
    }

    public Task DeleteProfileAsync(Guid profileId, CancellationToken cancellationToken = default) =>
        UpdateAsync(all => all.Remove(profileId), cancellationToken);

    private async Task UpdateAsync(Action<Dictionary<Guid, HiddenEntityRules>> change, CancellationToken cancellationToken)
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

    private async Task<Dictionary<Guid, HiddenEntityRules>> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(FilePath))
        {
            return [];
        }

        try
        {
            await using var stream = File.OpenRead(FilePath);
            return await JsonSerializer.DeserializeAsync<Dictionary<Guid, HiddenEntityRules>>(stream, Options, cancellationToken).ConfigureAwait(false) ?? [];
        }
        catch (JsonException)
        {
            // A damaged file shouldn't stop the app; keep it aside and start again with nothing hidden.
            File.Move(FilePath, FilePath + ".bad", overwrite: true);
            return [];
        }
    }
}

/// <summary>Rules held in memory, for tests and for when no store is configured.</summary>
public sealed class InMemoryHiddenEntityStore : IHiddenEntityStore
{
    private readonly Dictionary<Guid, HiddenEntityRules> _all = [];

    public Task<HiddenEntityRules> LoadAsync(Guid profileId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_all.GetValueOrDefault(profileId) ?? HiddenEntityRules.None);

    public Task SaveAsync(Guid profileId, HiddenEntityRules rules, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rules);
        _all[profileId] = rules;
        return Task.CompletedTask;
    }

    public Task DeleteProfileAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        _all.Remove(profileId);
        return Task.CompletedTask;
    }
}
