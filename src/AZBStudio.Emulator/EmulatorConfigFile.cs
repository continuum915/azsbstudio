using System.Text.Json;

namespace AZBStudio.Emulator;

/// <summary>Reads and writes the emulator's Config.json.</summary>
public static class EmulatorConfigFile
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static async Task<EmulatorConfig> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<EmulatorConfig>(stream, Options, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException($"'{path}' is not a valid emulator Config.json.");
    }

    /// <summary>Writes atomically, keeping the previous file as Config.json.bak.</summary>
    public static async Task WriteAsync(string path, EmulatorConfig config, CancellationToken cancellationToken = default)
    {
        var tempPath = path + ".tmp";
        await using (var stream = File.Create(tempPath))
        {
            await JsonSerializer.SerializeAsync(stream, config, Options, cancellationToken).ConfigureAwait(false);
        }

        if (File.Exists(path))
        {
            File.Copy(path, path + ".bak", overwrite: true);
        }

        File.Move(tempPath, path, overwrite: true);
    }

    public static string Serialize(EmulatorConfig config) => JsonSerializer.Serialize(config, Options);

    public static EmulatorConfig Deserialize(string json) =>
        JsonSerializer.Deserialize<EmulatorConfig>(json, Options)
        ?? throw new InvalidDataException("Not a valid emulator Config.json.");
}
