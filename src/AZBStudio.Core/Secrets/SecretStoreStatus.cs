namespace AZBStudio.Core.Secrets;

/// <summary>Whether secrets persist; <see cref="Warning"/> is shown in the UI when they don't.</summary>
public sealed record SecretStoreStatus(string? Warning);
