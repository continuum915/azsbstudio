using System.Text.Json;
using System.Text.Json.Serialization;

namespace AZBStudio.Core.Profiles;

/// <summary>Stores profiles as an indented JSON array in a single file.</summary>
public sealed class JsonProfileStore(string filePath) : IProfileStore
{
    internal static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public string FilePath { get; } = filePath;

    public async Task<IReadOnlyList<ConnectionProfile>> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(FilePath))
        {
            return [];
        }

        await using var stream = File.OpenRead(FilePath);
        var profiles = await JsonSerializer.DeserializeAsync<List<ConnectionProfile>>(stream, SerializerOptions, cancellationToken)
            .ConfigureAwait(false);
        return profiles ?? [];
    }

    public async Task SaveAsync(IReadOnlyList<ConnectionProfile> profiles, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);

        // Write to a temp file first so a crash never leaves a half-written profile list.
        var tempPath = FilePath + ".tmp";
        await using (var stream = File.Create(tempPath))
        {
            await JsonSerializer.SerializeAsync(stream, profiles.ToList(), SerializerOptions, cancellationToken)
                .ConfigureAwait(false);
        }

        File.Move(tempPath, FilePath, overwrite: true);
    }
}
