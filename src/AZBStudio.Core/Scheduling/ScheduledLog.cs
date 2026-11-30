using System.Text.Json;
using System.Text.Json.Serialization;

namespace AZBStudio.Core.Scheduling;

/// <summary>A message AZBStudio scheduled: enough to show it in a list and cancel it.</summary>
public sealed record ScheduledEntry
{
    public required long SequenceNumber { get; init; }

    public required DateTimeOffset EnqueueAt { get; init; }

    public string? Subject { get; init; }

    public string? MessageId { get; init; }

    /// <summary>The MassTransit message type, when it was sent as one.</summary>
    public string? MessageType { get; init; }

    /// <summary>The start of the body, for the list.</summary>
    public string? BodyPreview { get; init; }

    public DateTimeOffset ScheduledOn { get; init; }
}

/// <summary>
/// The messages scheduled from AZBStudio, per profile and send target. Service Bus can't list a topic's scheduled
/// messages, so this is the only way to show (and cancel) them later. Queues are listed by peeking instead.
/// </summary>
public interface IScheduledLog
{
    /// <summary>Entries still due after <paramref name="now"/>; ones whose time has passed are forgotten.</summary>
    Task<IReadOnlyList<ScheduledEntry>> LoadAsync(Guid profileId, string target, DateTimeOffset now, CancellationToken cancellationToken = default);

    Task AddAsync(Guid profileId, string target, ScheduledEntry entry, CancellationToken cancellationToken = default);

    /// <summary>Forgets entries once they're cancelled.</summary>
    Task RemoveAsync(Guid profileId, string target, IReadOnlyCollection<long> sequenceNumbers, CancellationToken cancellationToken = default);

    Task DeleteProfileAsync(Guid profileId, CancellationToken cancellationToken = default);
}

/// <summary>Keeps the log in one indented JSON file, written through a temp file.</summary>
public sealed class JsonScheduledLog(string filePath, TimeProvider? time = null) : IScheduledLog, IDisposable
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public string FilePath { get; } = filePath;

    public void Dispose() => _gate.Dispose();

    public async Task<IReadOnlyList<ScheduledEntry>> LoadAsync(Guid profileId, string target, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var all = await ReadAsync(cancellationToken).ConfigureAwait(false);
            return [.. all.Where(e => e.ProfileId == profileId && e.Target == target && e.Item.EnqueueAt > now).Select(e => e.Item).OrderBy(e => e.EnqueueAt).ThenBy(e => e.SequenceNumber)];
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task AddAsync(Guid profileId, string target, ScheduledEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return UpdateAsync(all =>
        {
            all.RemoveAll(e => e.ProfileId == profileId && e.Target == target && e.Item.SequenceNumber == entry.SequenceNumber);
            all.Add(new Entry(profileId, target, entry));
        }, cancellationToken);
    }

    public Task RemoveAsync(Guid profileId, string target, IReadOnlyCollection<long> sequenceNumbers, CancellationToken cancellationToken = default) =>
        UpdateAsync(all => all.RemoveAll(e => e.ProfileId == profileId && e.Target == target && sequenceNumbers.Contains(e.Item.SequenceNumber)), cancellationToken);

    public Task DeleteProfileAsync(Guid profileId, CancellationToken cancellationToken = default) =>
        UpdateAsync(all => all.RemoveAll(e => e.ProfileId == profileId), cancellationToken);

    private async Task UpdateAsync(Action<List<Entry>> change, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var all = await ReadAsync(cancellationToken).ConfigureAwait(false);
            // Entries whose time has passed were enqueued (or cancelled elsewhere); there's nothing left to cancel.
            var now = _time.GetUtcNow();
            all.RemoveAll(e => e.Item.EnqueueAt <= now);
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
            // A damaged file shouldn't stop scheduling; keep it aside and start again.
            File.Move(FilePath, FilePath + ".bad", overwrite: true);
            return [];
        }
    }

    private sealed record Entry(Guid ProfileId, string Target, ScheduledEntry Item);
}

/// <summary>The log held in memory, for tests and for when no file is configured.</summary>
public sealed class InMemoryScheduledLog : IScheduledLog
{
    private readonly List<(Guid Profile, string Target, ScheduledEntry Entry)> _all = [];

    public Task<IReadOnlyList<ScheduledEntry>> LoadAsync(Guid profileId, string target, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ScheduledEntry>>([.. _all.Where(e => e.Profile == profileId && e.Target == target && e.Entry.EnqueueAt > now).Select(e => e.Entry).OrderBy(e => e.EnqueueAt).ThenBy(e => e.SequenceNumber)]);

    public Task AddAsync(Guid profileId, string target, ScheduledEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _all.RemoveAll(e => e.Profile == profileId && e.Target == target && e.Entry.SequenceNumber == entry.SequenceNumber);
        _all.Add((profileId, target, entry));
        return Task.CompletedTask;
    }

    public Task RemoveAsync(Guid profileId, string target, IReadOnlyCollection<long> sequenceNumbers, CancellationToken cancellationToken = default)
    {
        _all.RemoveAll(e => e.Profile == profileId && e.Target == target && sequenceNumbers.Contains(e.Entry.SequenceNumber));
        return Task.CompletedTask;
    }

    public Task DeleteProfileAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        _all.RemoveAll(e => e.Profile == profileId);
        return Task.CompletedTask;
    }
}
