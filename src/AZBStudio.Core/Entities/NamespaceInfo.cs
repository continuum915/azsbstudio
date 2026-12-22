namespace AZBStudio.Core.Entities;

public enum NamespaceTier
{
    /// <summary>Not known: the emulator, or a role that can't read it. Nothing is ruled out.</summary>
    Unknown,
    Basic,
    Standard,
    Premium,
}

/// <summary>The namespace behind a connection, and what its pricing tier allows.</summary>
public sealed record NamespaceInfo(string Name, NamespaceTier Tier)
{
    /// <summary>
    /// Basic has queues only, without sessions, duplicate detection, forwarding or a default time to live
    /// (learn.microsoft.com/azure/service-bus-messaging/service-bus-resource-manager-exceptions).
    /// </summary>
    public bool IsBasic => Tier == NamespaceTier.Basic;
}
