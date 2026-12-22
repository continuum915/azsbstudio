using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;

namespace AZBStudio.Core.Capture;

/// <summary>Keeps captures on this computer, so a long one survives a crash or a restart.</summary>
public interface ICaptureStore
{
    /// <summary>The profile's saved captures, newest first, without their messages. Unreadable files are skipped.</summary>
    Task<IReadOnlyList<CaptureSummary>> ListAsync(Guid profileId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ServiceBusMessageView>> LoadMessagesAsync(CaptureInfo info, CancellationToken cancellationToken = default);

    Task<ICaptureWriter> CreateAsync(CaptureInfo info, CancellationToken cancellationToken = default);

    /// <summary>Records that a leftover subscription is gone, so it isn't looked for again.</summary>
    Task MarkSubscriptionRemovedAsync(CaptureInfo info, CancellationToken cancellationToken = default);

    Task DeleteAsync(CaptureInfo info, CancellationToken cancellationToken = default);

    Task DeleteProfileAsync(Guid profileId, CancellationToken cancellationToken = default);
}

/// <summary>Appends to one capture. Each call is on disk when it returns.</summary>
public interface ICaptureWriter : IAsyncDisposable
{
    Task AppendAsync(IReadOnlyList<ServiceBusMessageView> messages, long missed, CancellationToken cancellationToken = default);

    Task NoteAsync(CaptureNote note, CancellationToken cancellationToken = default);

    /// <summary>Records the temporary subscription's name before it's added, so a later run can remove it after a crash.</summary>
    Task SubscriptionAsync(string name, CancellationToken cancellationToken = default);

    Task SubscriptionRemovedAsync(CancellationToken cancellationToken = default);

    Task StopAsync(DateTimeOffset at, long missed, CancellationToken cancellationToken = default);
}

/// <summary>
/// One JSON-lines file per capture, in a folder per profile: the capture, then messages, notes and the missed count
/// as they happen. Appending never rewrites what's already there, and a line cut short by a crash is ignored.
/// </summary>
public sealed class JsonCaptureStore(string directory) : ICaptureStore
{
    private const string MessagePrefix = "{\"message\":";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public Task<IReadOnlyList<CaptureSummary>> ListAsync(Guid profileId, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<CaptureSummary>>(() =>
        {
            var folder = Folder(profileId);
            if (!Directory.Exists(folder))
            {
                return [];
            }

            var found = new List<CaptureSummary>();
            foreach (var file in Directory.EnumerateFiles(folder, "*.jsonl"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (Summarize(file, profileId) is { } summary)
                    {
                        found.Add(summary);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            return [.. found.OrderByDescending(s => s.Info.StartedAt)];
        }, cancellationToken);

    public Task<IReadOnlyList<ServiceBusMessageView>> LoadMessagesAsync(CaptureInfo info, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(info);
        return Task.Run<IReadOnlyList<ServiceBusMessageView>>(() =>
        {
            var messages = new List<ServiceBusMessageView>();
            foreach (var line in ReadLines(FileFor(info)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (line.StartsWith(MessagePrefix, StringComparison.Ordinal) && Parse(line)?.Message is { } saved)
                {
                    messages.Add(saved.ToView());
                }
            }

            return messages;
        }, cancellationToken);
    }

    /// <summary>Reads any capture file, wherever it is, for importing. A line cut short by a crash counts as a problem.</summary>
    internal static MessageFile ReadFile(string file, CancellationToken cancellationToken)
    {
        SavedInfo? info = null;
        var messages = new List<ServiceBusMessageView>();
        var problems = new List<string>();
        var position = 0;
        foreach (var line in ReadLines(file))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!line.StartsWith(MessagePrefix, StringComparison.Ordinal))
            {
                info ??= Parse(line)?.Capture;
                continue;
            }

            position++;
            if (TryRead(line) is { } message)
            {
                messages.Add(message with { SequenceNumber = position });
            }
            else
            {
                problems.Add($"Message {position}: the line is damaged or incomplete.");
            }
        }

        if (info is null)
        {
            throw new InvalidDataException("It starts like a capture file, but its first line can't be read.");
        }

        var source = info.ToInfo(Guid.Empty);
        return new MessageFile(Path.GetFileName(file), messages)
        {
            Source = source.Path,
            SavedAt = source.StartedAt,
            IsCapture = true,
            Problems = problems,
            IsOlderFormat = info.Version < 2,
        };
    }

    private static ServiceBusMessageView? TryRead(string line)
    {
        try
        {
            return Parse(line)?.Message?.ToView();
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            return null;
        }
    }

    public async Task<ICaptureWriter> CreateAsync(CaptureInfo info, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(info);
        Directory.CreateDirectory(Folder(info.ProfileId));
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.Read, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows())
        {
            // Message bodies can be sensitive: readable by this user only.
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        var writer = new Writer(new FileStream(FileFor(info), options));
        await writer.WriteAsync([new Line { Capture = SavedInfo.From(info) }], cancellationToken).ConfigureAwait(false);
        return writer;
    }

    public async Task MarkSubscriptionRemovedAsync(CaptureInfo info, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(info);

        // Starts on a new line: a crash can leave the last one unfinished.
        var line = "\n" + JsonSerializer.Serialize(new Line { SubscriptionRemoved = true }, Options) + "\n";
        await File.AppendAllTextAsync(FileFor(info), line, cancellationToken).ConfigureAwait(false);
    }

    public Task DeleteAsync(CaptureInfo info, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(info);
        var file = FileFor(info);
        if (File.Exists(file))
        {
            File.Delete(file);
        }

        return Task.CompletedTask;
    }

    public Task DeleteProfileAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        var folder = Folder(profileId);
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }

        return Task.CompletedTask;
    }

    private string Folder(Guid profileId) => Path.Combine(directory, profileId.ToString("N"));

    private string FileFor(CaptureInfo info) => Path.Combine(Folder(info.ProfileId), $"{info.Id:N}.jsonl");

    private static CaptureSummary? Summarize(string file, Guid profileId)
    {
        CaptureInfo? info = null;
        var count = 0;
        long missed = 0;
        DateTimeOffset? stopped = null;
        var notes = new List<CaptureNote>();
        string? subscription = null;
        foreach (var line in ReadLines(file))
        {
            if (line.StartsWith(MessagePrefix, StringComparison.Ordinal))
            {
                // Counted, not parsed: a long capture can hold thousands. A line cut short doesn't end like this.
                count += line.EndsWith("}}", StringComparison.Ordinal) ? 1 : 0;
                continue;
            }

            if (Parse(line) is not { } entry)
            {
                continue;
            }

            info ??= entry.Capture?.ToInfo(profileId);
            missed = entry.Missed ?? missed;
            stopped = entry.StoppedAt ?? stopped;
            subscription = entry.SubscriptionRemoved == true ? null : entry.Subscription ?? subscription;
            if (entry.Note is { } note)
            {
                notes.Add(note);
            }
        }

        return info is null ? null : new CaptureSummary(info, count, missed, stopped, notes)
        {
            LeftoverSubscription = subscription is null || IsBeingWritten(file) ? null : EntityPath.SubscriptionPath(info.Path.Name, subscription),
        };
    }

    /// <summary>True while another running copy of the app is recording to this file.</summary>
    private static bool IsBeingWritten(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>Reads while a capture may still be writing.</summary>
    private static IEnumerable<string> ReadLines(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            yield return line;
        }
    }

    private static Line? Parse(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<Line>(line, Options);
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            return null;
        }
    }

    private sealed class Writer(FileStream stream) : ICaptureWriter
    {
        private readonly SemaphoreSlim _gate = new(1, 1);

        public Task AppendAsync(IReadOnlyList<ServiceBusMessageView> messages, long missed, CancellationToken cancellationToken = default) =>
            WriteAsync([.. messages.Select(m => new Line { Message = SavedMessage.From(m) }), new Line { Missed = missed }], cancellationToken);

        public Task NoteAsync(CaptureNote note, CancellationToken cancellationToken = default) =>
            WriteAsync([new Line { Note = note }], cancellationToken);

        public Task SubscriptionAsync(string name, CancellationToken cancellationToken = default) =>
            WriteAsync([new Line { Subscription = name }], cancellationToken);

        public Task SubscriptionRemovedAsync(CancellationToken cancellationToken = default) =>
            WriteAsync([new Line { SubscriptionRemoved = true }], cancellationToken);

        public Task StopAsync(DateTimeOffset at, long missed, CancellationToken cancellationToken = default) =>
            WriteAsync([new Line { StoppedAt = at, Missed = missed }], cancellationToken);

        public async Task WriteAsync(IReadOnlyList<Line> lines, CancellationToken cancellationToken)
        {
            var text = new StringBuilder();
            foreach (var line in lines)
            {
                text.Append(JsonSerializer.Serialize(line, Options)).Append('\n');
            }

            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(text.ToString()), cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            _gate.Dispose();
        }
    }

    /// <summary>One line of the file: exactly one kind of entry (a stop also carries the final missed count).</summary>
    private sealed record Line
    {
        public SavedInfo? Capture { get; init; }

        public SavedMessage? Message { get; init; }

        public CaptureNote? Note { get; init; }

        public long? Missed { get; init; }

        public DateTimeOffset? StoppedAt { get; init; }

        public string? Subscription { get; init; }

        public bool? SubscriptionRemoved { get; init; }
    }

    /// <summary>Version 1 had no number, and its messages lack reply-to, To and time to live.</summary>
    private sealed record SavedInfo(Guid Id, bool Topic, string Name, string? Filter, DateTimeOffset StartedAt, int Version = 1, bool? Tail = null)
    {
        public static SavedInfo From(CaptureInfo info) => new(info.Id, info.IsTopic, info.Path.Name, info.Filter, info.StartedAt, Version: 2, Tail: info.IsTail ? true : null);

        public CaptureInfo ToInfo(Guid profileId) => new()
        {
            Id = Id,
            ProfileId = profileId,
            Path = Topic ? EntityPath.TopicPath(Name) : EntityPath.Queue(Name),
            Filter = Filter,
            StartedAt = StartedAt,
            IsTail = Tail == true,
        };
    }

    private sealed record SavedMessage
    {
        public long Seq { get; init; }

        public string? Id { get; init; }

        public string? CorrelationId { get; init; }

        public string? SessionId { get; init; }

        public string? Subject { get; init; }

        public string? ContentType { get; init; }

        public string? To { get; init; }

        public string? ReplyTo { get; init; }

        public string? ReplyToSessionId { get; init; }

        public TimeSpan? TimeToLive { get; init; }

        public DateTimeOffset Enqueued { get; init; }

        public DateTimeOffset? ScheduledFor { get; init; }

        public int Deliveries { get; init; }

        public MessageState State { get; init; }

        public Dictionary<string, TypedValue> Properties { get; init; } = [];

        public byte[] Body { get; init; } = [];

        public static SavedMessage From(ServiceBusMessageView m) => new()
        {
            Seq = m.SequenceNumber,
            Id = m.MessageId,
            CorrelationId = m.CorrelationId,
            SessionId = m.SessionId,
            Subject = m.Subject,
            ContentType = m.ContentType,
            To = m.To,
            ReplyTo = m.ReplyTo,
            ReplyToSessionId = m.ReplyToSessionId,
            TimeToLive = m.TimeToLive,
            Enqueued = m.EnqueuedTime,
            ScheduledFor = m.ScheduledEnqueueTime,
            Deliveries = m.DeliveryCount,
            State = m.State,
            Properties = m.ApplicationProperties.ToDictionary(p => p.Key, p => TypedValue.From(p.Value)),
            Body = m.Body.ToArray(),
        };

        public ServiceBusMessageView ToView() => new(
            Seq, Id, CorrelationId, SessionId, Subject, ContentType, Enqueued, ScheduledFor, Deliveries, null, null,
            Properties.ToDictionary(p => p.Key, p => p.Value.ToValue()), Body)
        {
            State = State,
            To = To,
            ReplyTo = ReplyTo,
            ReplyToSessionId = ReplyToSessionId,
            TimeToLive = TimeToLive,
        };
    }
}
