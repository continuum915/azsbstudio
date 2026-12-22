using System.Text.Json;

namespace AZBStudio.Core.Navigation;

/// <summary>How the sidebar was laid out for a profile: tree or flat, which groups, topics and sections were open, and what is pinned.</summary>
public sealed record SidebarLayout(bool Flat, IReadOnlyList<string> Open, IReadOnlyList<string> ClosedSections)
{
    public static SidebarLayout Default { get; } = new(false, [], []);

    /// <summary>Entities pinned to the top, as "queue:name" or "topic:name". Files from before pins don't have it.</summary>
    public IReadOnlyList<string> Pinned { get; init; } = [];

    public bool IsDefault => !Flat && Open.Count == 0 && ClosedSections.Count == 0 && Pinned.Count == 0;
}

/// <summary>Each profile's <see cref="SidebarLayout"/>.</summary>
public interface ISidebarLayoutStore
{
    Task<SidebarLayout> LoadAsync(Guid profileId, CancellationToken cancellationToken = default);

    Task SaveAsync(Guid profileId, SidebarLayout layout, CancellationToken cancellationToken = default);

    /// <summary>Forgets the layout of a deleted profile.</summary>
    Task DeleteProfileAsync(Guid profileId, CancellationToken cancellationToken = default);
}

/// <summary>Keeps every profile's layout in one JSON file, written through a temp file.</summary>
public sealed class JsonSidebarLayoutStore(string filePath) : ISidebarLayoutStore, IDisposable
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly SemaphoreSlim _gate = new(1, 1);

    public string FilePath { get; } = filePath;

    public void Dispose() => _gate.Dispose();

    public async Task<SidebarLayout> LoadAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var all = await ReadAsync(cancellationToken).ConfigureAwait(false);
            return all.GetValueOrDefault(profileId) ?? SidebarLayout.Default;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task SaveAsync(Guid profileId, SidebarLayout layout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(layout);
        return UpdateAsync(all =>
        {
            if (layout.IsDefault)
            {
                all.Remove(profileId);
            }
            else
            {
                all[profileId] = layout;
            }
        }, cancellationToken);
    }

    public Task DeleteProfileAsync(Guid profileId, CancellationToken cancellationToken = default) =>
        UpdateAsync(all => all.Remove(profileId), cancellationToken);

    private async Task UpdateAsync(Action<Dictionary<Guid, SidebarLayout>> change, CancellationToken cancellationToken)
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

    private async Task<Dictionary<Guid, SidebarLayout>> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(FilePath))
        {
            return [];
        }

        try
        {
            await using var stream = File.OpenRead(FilePath);
            return await JsonSerializer.DeserializeAsync<Dictionary<Guid, SidebarLayout>>(stream, Options, cancellationToken).ConfigureAwait(false) ?? [];
        }
        catch (JsonException)
        {
            // A damaged file shouldn't stop the app; keep it aside and start again with the default layout.
            File.Move(FilePath, FilePath + ".bad", overwrite: true);
            return [];
        }
    }
}

/// <summary>Layouts held in memory, for tests and for when no store is configured.</summary>
public sealed class InMemorySidebarLayoutStore : ISidebarLayoutStore
{
    private readonly Dictionary<Guid, SidebarLayout> _all = [];

    public Task<SidebarLayout> LoadAsync(Guid profileId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_all.GetValueOrDefault(profileId) ?? SidebarLayout.Default);

    public Task SaveAsync(Guid profileId, SidebarLayout layout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(layout);
        _all[profileId] = layout;
        return Task.CompletedTask;
    }

    public Task DeleteProfileAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        _all.Remove(profileId);
        return Task.CompletedTask;
    }
}
