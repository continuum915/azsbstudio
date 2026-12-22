using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;

namespace AZBStudio.Core.Services;

/// <summary>Sends to one queue or topic repeatedly over one open link.</summary>
public interface IMessageSender : IAsyncDisposable
{
    /// <summary>
    /// Sends the messages in as few requests as they fit in. When a later request fails after earlier ones went, throws
    /// <see cref="PartialSendException"/> saying how many were sent.
    /// </summary>
    Task SendAsync(IReadOnlyList<OutgoingMessage> messages, CancellationToken cancellationToken = default);
}

/// <summary>A sender over the service's one-shot method.</summary>
internal sealed class PerCallMessageSender(IMessageService messages, EntityPath path) : IMessageSender
{
    public Task SendAsync(IReadOnlyList<OutgoingMessage> outgoing, CancellationToken cancellationToken = default) =>
        messages.SendAsync(path, outgoing, cancellationToken);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
