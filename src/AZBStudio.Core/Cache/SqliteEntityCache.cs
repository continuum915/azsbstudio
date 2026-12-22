using System.Globalization;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Services;
using Microsoft.Data.Sqlite;

namespace AZBStudio.Core.Cache;

/// <summary>One SQLite file per profile holding the entity index.</summary>
public sealed class SqliteEntityCache(Func<Guid, string> databasePath) : IEntityCache
{
    private const string Schema = """
        CREATE TABLE IF NOT EXISTS entity (
            path        TEXT PRIMARY KEY,
            kind        INTEGER NOT NULL,
            name        TEXT NOT NULL,
            topic       TEXT,
            subscription TEXT,
            settings    TEXT NOT NULL,
            first_seen  TEXT NOT NULL,
            last_seen   TEXT NOT NULL,
            removed_at  TEXT,
            seen_removed INTEGER NOT NULL DEFAULT 0,
            hidden      INTEGER NOT NULL DEFAULT 0
        );
        PRAGMA user_version = 1;
        """;

    public async Task<IReadOnlyList<CachedEntity>> LoadAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(profileId, cancellationToken).ConfigureAwait(false);
        return await ReadAllAsync(connection, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<EntityCacheDiff> ReconcileAsync(
        Guid profileId,
        IReadOnlyCollection<EntityDescriptor> current,
        Func<EntityPath, bool> inScope,
        DateTimeOffset syncedAt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(inScope);

        await using var connection = await OpenAsync(profileId, cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var existing = (await ReadAllAsync(connection, tx, cancellationToken).ConfigureAwait(false))
            .ToDictionary(e => e.Path);
        var added = new List<EntityPath>();
        var changed = new List<EntityPath>();
        var removed = new List<EntityPath>();
        var now = Format(syncedAt);

        foreach (var entity in current)
        {
            if (!existing.Remove(entity.Path, out var old))
            {
                added.Add(entity.Path);
                await ExecAsync(connection, tx, """
                    INSERT INTO entity (path, kind, name, topic, subscription, settings, first_seen, last_seen)
                    VALUES ($path, $kind, $name, $topic, $sub, $settings, $now, $now)
                    """, cancellationToken, P("$path", Key(entity.Path)), P("$kind", (int)entity.Path.Kind), P("$name", entity.Path.Name),
                    P("$topic", entity.Path.Topic), P("$sub", entity.Path.Subscription), P("$settings", entity.SettingsJson), P("$now", now)).ConfigureAwait(false);
                continue;
            }

            if (old.IsRemoved)
            {
                // It came back (recreated outside the app): treat as new.
                added.Add(entity.Path);
            }
            else if (!string.Equals(old.Descriptor.SettingsJson, entity.SettingsJson, StringComparison.Ordinal))
            {
                changed.Add(entity.Path);
            }

            await ExecAsync(connection, tx, """
                UPDATE entity SET settings = $settings, last_seen = $now, removed_at = NULL, seen_removed = 0, hidden = 0
                WHERE path = $path
                """, cancellationToken, P("$path", Key(entity.Path)), P("$settings", entity.SettingsJson), P("$now", now)).ConfigureAwait(false);
        }

        // Whatever is left was not returned by this sync.
        foreach (var missing in existing.Values.Where(e => inScope(e.Path)))
        {
            if (!missing.IsRemoved)
            {
                removed.Add(missing.Path);
                await ExecAsync(connection, tx, "UPDATE entity SET removed_at = $now WHERE path = $path",
                    cancellationToken, P("$path", Key(missing.Path)), P("$now", now)).ConfigureAwait(false);
            }
        }

        // Removed rows the user has already seen leave the tree now.
        await ExecAsync(connection, tx, "UPDATE entity SET hidden = 1 WHERE removed_at IS NOT NULL AND seen_removed = 1", cancellationToken).ConfigureAwait(false);

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new EntityCacheDiff(added, changed, removed);
    }

    public async Task UpsertAsync(Guid profileId, EntityDescriptor entity, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        await using var connection = await OpenAsync(profileId, cancellationToken).ConfigureAwait(false);
        await ExecAsync(connection, null, """
            INSERT INTO entity (path, kind, name, topic, subscription, settings, first_seen, last_seen)
            VALUES ($path, $kind, $name, $topic, $sub, $settings, $now, $now)
            ON CONFLICT(path) DO UPDATE SET settings = excluded.settings, last_seen = excluded.last_seen,
                removed_at = NULL, seen_removed = 0, hidden = 0
            """, cancellationToken, P("$path", Key(entity.Path)), P("$kind", (int)entity.Path.Kind), P("$name", entity.Path.Name),
            P("$topic", entity.Path.Topic), P("$sub", entity.Path.Subscription), P("$settings", entity.SettingsJson), P("$now", Format(now))).ConfigureAwait(false);
    }

    public async Task MarkRemovedAsync(Guid profileId, EntityPath path, DateTimeOffset removedAt, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(profileId, cancellationToken).ConfigureAwait(false);
        await ExecAsync(connection, null, "UPDATE entity SET removed_at = $at WHERE path = $path AND removed_at IS NULL",
            cancellationToken, P("$path", Key(path)), P("$at", Format(removedAt))).ConfigureAwait(false);
    }

    public async Task ForgetAsync(Guid profileId, EntityPath path, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(profileId, cancellationToken).ConfigureAwait(false);
        await ExecAsync(connection, null, "DELETE FROM entity WHERE path = $path", cancellationToken, P("$path", Key(path))).ConfigureAwait(false);
    }

    public async Task MarkSeenAsync(Guid profileId, IReadOnlyCollection<EntityPath> paths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
        {
            return;
        }

        await using var connection = await OpenAsync(profileId, cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var path in paths)
        {
            await ExecAsync(connection, tx, "UPDATE entity SET seen_removed = 1 WHERE path = $path AND removed_at IS NOT NULL",
                cancellationToken, P("$path", Key(path))).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task PurgeRemovedAsync(Guid profileId, DateTimeOffset olderThan, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(profileId, cancellationToken).ConfigureAwait(false);
        await ExecAsync(connection, null, "DELETE FROM entity WHERE removed_at IS NOT NULL AND removed_at < $cutoff",
            cancellationToken, P("$cutoff", Format(olderThan))).ConfigureAwait(false);
    }

    public async Task ClearAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(profileId, cancellationToken).ConfigureAwait(false);
        await ExecAsync(connection, null, "DELETE FROM entity", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stable primary key: kind plus full path, so a queue and a topic can share a name.</summary>
    internal static string Key(EntityPath path) => $"{(int)path.Kind}:{path}";

    private async Task<SqliteConnection> OpenAsync(Guid profileId, CancellationToken cancellationToken)
    {
        var file = databasePath(profileId);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await ExecAsync(connection, null, Schema, cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static async Task<List<CachedEntity>> ReadAllAsync(SqliteConnection connection, SqliteTransaction? tx, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT kind, name, topic, subscription, settings, first_seen, last_seen, removed_at, hidden FROM entity";
        var result = new List<CachedEntity>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var path = new EntityPath(
                (EntityKind)reader.GetInt32(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3));
            result.Add(new CachedEntity(
                new EntityDescriptor(path, reader.GetString(4)),
                Parse(reader.GetString(5)),
                Parse(reader.GetString(6)),
                reader.IsDBNull(7) ? null : Parse(reader.GetString(7)),
                reader.GetInt32(8) != 0));
        }

        return result;
    }

    private static async Task ExecAsync(SqliteConnection connection, SqliteTransaction? tx, string sql, CancellationToken cancellationToken, params SqliteParameter[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static SqliteParameter P(string name, object? value) => new(name, value ?? DBNull.Value);

    // ISO 8601 in UTC sorts correctly as text.
    private static string Format(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static DateTimeOffset Parse(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
}
