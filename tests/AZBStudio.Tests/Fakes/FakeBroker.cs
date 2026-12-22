using AZBStudio.Core.Messaging;
using AZBStudio.Core.Services;

namespace AZBStudio.Tests.Fakes;

/// <summary>One entity's messages, read by peek or by receive and complete, safe to use from several threads.</summary>
internal sealed class FakeBroker : IMessageReader
{
    private readonly Lock _lock = new();
    private readonly List<ServiceBusMessageView> _messages = [];
    private readonly List<long> _completed = [];

    public volatile Exception? Fail;

    public int Peeks;

    public int Receives;

    public Func<Task>? OnComplete { get; set; }

    public IReadOnlyList<long> Completed
    {
        get
        {
            lock (_lock)
            {
                return [.. _completed];
            }
        }
    }

    public void Add(params long[] sequences)
    {
        lock (_lock)
        {
            _messages.AddRange(sequences.Select(s => FakeMessageService.Message(0) with { SequenceNumber = s, MessageId = $"m{s}" }));
        }
    }

    public void Add(params ServiceBusMessageView[] messages)
    {
        lock (_lock)
        {
            _messages.AddRange(messages);
        }
    }

    /// <summary>What a consumer does: takes a message away.</summary>
    public void Take(long sequence)
    {
        lock (_lock)
        {
            _messages.RemoveAll(m => m.SequenceNumber == sequence);
        }
    }

    /// <summary>A message service whose readers all read this broker.</summary>
    public IMessageService Service => new FakeMessageService { Reader = _ => this };

    public Task<IReadOnlyList<ServiceBusMessageView>> PeekAsync(long? fromSequenceNumber, int maxMessages, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Peeks);
        return Take(m => m.SequenceNumber >= (fromSequenceNumber ?? 0), maxMessages);
    }

    public async Task<IReadOnlyList<ServiceBusMessageView>> ReceiveAsync(int maxMessages, TimeSpan maxWait, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Receives);
        var batch = await Take(_ => true, maxMessages);
        if (batch.Count == 0)
        {
            await Task.Delay(maxWait, cancellationToken);
        }

        return batch;
    }

    private Task<IReadOnlyList<ServiceBusMessageView>> Take(Func<ServiceBusMessageView, bool> which, int max)
    {
        if (Fail is { } error)
        {
            return Task.FromException<IReadOnlyList<ServiceBusMessageView>>(error);
        }

        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<ServiceBusMessageView>>([.. _messages.Where(which).Take(max)]);
        }
    }

    public async Task CompleteAsync(IReadOnlyList<ServiceBusMessageView> messages, CancellationToken cancellationToken = default)
    {
        if (OnComplete is not null)
        {
            await OnComplete();
        }

        lock (_lock)
        {
            foreach (var m in messages)
            {
                _messages.RemoveAll(x => x.SequenceNumber == m.SequenceNumber);
                _completed.Add(m.SequenceNumber);
            }
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
