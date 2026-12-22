using AZBStudio.Core.Entities;
using AZBStudio.Core.Profiles;

namespace AZBStudio.Core.Comparison;

/// <summary>One side of a comparison: what a profile's namespace holds, and how far that can be relied on.</summary>
public sealed record NamespaceSnapshot(ConnectionProfile Profile, IReadOnlyList<EntityDescriptor> Entities, DateTimeOffset ReadAt)
{
    /// <summary>The namespace couldn't be read, so this is the list saved on this computer.</summary>
    public bool IsSaved { get; init; }

    /// <summary>False when the list may leave entities out, so one that isn't on it can't be called missing.</summary>
    public bool IsComplete { get; init; } = true;

    /// <summary>Topics whose subscriptions couldn't be read.</summary>
    public IReadOnlyList<string> UnreadTopics { get; init; } = [];

    /// <summary>Why the namespace, or part of it, couldn't be read; null when all of it was.</summary>
    public string? Problem { get; init; }

    /// <summary>False when it couldn't be read and nothing was saved either.</summary>
    public bool HasData { get; init; } = true;
}
