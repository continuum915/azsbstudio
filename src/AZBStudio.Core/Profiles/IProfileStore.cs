namespace AZBStudio.Core.Profiles;

/// <summary>Loads and saves the list of connection profiles (no secrets).</summary>
public interface IProfileStore
{
    Task<IReadOnlyList<ConnectionProfile>> LoadAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(IReadOnlyList<ConnectionProfile> profiles, CancellationToken cancellationToken = default);
}
