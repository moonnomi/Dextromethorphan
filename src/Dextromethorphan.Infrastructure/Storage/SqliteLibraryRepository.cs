using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Dextromethorphan.Core.Abstractions;
using Dextromethorphan.Core.Library;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Library;
using Microsoft.Data.Sqlite;

namespace Dextromethorphan.Infrastructure.Storage;

public sealed class SqliteLibraryRepository(
    AppPaths paths,
    IApplicationLog? applicationLog = null) : ILibraryRepository
{
    public const int CurrentSchemaVersion = 9;
    internal string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = paths.DatabaseFile,
        Mode = SqliteOpenMode.ReadWriteCreate,
        // WAL already provides concurrent readers and a writer. SQLite's
        // process-wide shared page cache uses a different locking model and
        // is explicitly a poor fit for WAL, especially across an app restart.
        Cache = SqliteCacheMode.Default,
        Pooling = true
    }.ToString();

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        paths.EnsureCreated();
        var migratedLegacyDatabase =
            await SqliteDatabaseMaintenance.MigrateLegacyDatabaseAsync(
                paths,
                cancellationToken);
        var databaseExisted = File.Exists(paths.DatabaseFile)
            && new FileInfo(paths.DatabaseFile).Length > 0;
        string? backup = null;
        var fromVersion = 0;
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await ExecuteScriptAsync(
                connection,
                "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY;",
                cancellationToken);
            fromVersion = await GetSchemaVersionAsync(connection, cancellationToken);
            if (fromVersion > CurrentSchemaVersion)
                throw new InvalidOperationException(
                    $"Library schema {fromVersion} is newer than this application supports ({CurrentSchemaVersion}).");
            if (databaseExisted && fromVersion < CurrentSchemaVersion)
                backup = await SqliteDatabaseMaintenance.CreateBackupAsync(
                    paths,
                    cancellationToken: cancellationToken);
            for (var version = fromVersion + 1; version <= CurrentSchemaVersion; version++)
                await ApplyMigrationAsync(connection, version, cancellationToken);
            await RepairRequiredSchemaObjectsAsync(connection, cancellationToken);
            var health = await SqliteDatabaseMaintenance.CheckIntegrityAsync(
                connection,
                cancellationToken);
            if (!health.IsHealthy)
                throw new DatabaseCorruptionException(
                    health.Message,
                    paths.DatabaseFile);
            applicationLog?.Write(
                ApplicationLogLevel.Information,
                "database",
                "initialized",
                new Dictionary<string, object?>
                {
                    ["fromVersion"] = fromVersion,
                    ["schemaVersion"] = health.SchemaVersion,
                    ["backupCreated"] = backup is not null,
                    ["migratedLegacyDatabase"] = migratedLegacyDatabase
                });
        }
        catch (DatabaseCorruptionException exception)
        {
            applicationLog?.Write(
                ApplicationLogLevel.Critical,
                "database",
                "integrity-check-failed",
                new Dictionary<string, object?> { ["database"] = paths.DatabaseFile },
                exception);
            throw;
        }
        catch (SqliteException exception) when (
            exception.SqliteErrorCode is 11 or 26)
        {
            var corruption = new DatabaseCorruptionException(
                exception.Message,
                paths.DatabaseFile);
            applicationLog?.Write(
                ApplicationLogLevel.Critical,
                "database",
                "open-corrupt",
                new Dictionary<string, object?> { ["database"] = paths.DatabaseFile },
                corruption);
            throw corruption;
        }
        catch (Exception exception)
        {
            SqliteConnection.ClearAllPools();
            if (backup is not null)
            {
                try
                {
                    await SqliteDatabaseMaintenance.RestoreBackupAsync(
                        paths,
                        backup,
                        cancellationToken);
                }
                catch
                {
                    backup = null;
                }
            }
            applicationLog?.Write(
                ApplicationLogLevel.Error,
                "database",
                "migration-failed",
                new Dictionary<string, object?>
                {
                    ["fromVersion"] = fromVersion,
                    ["targetVersion"] = CurrentSchemaVersion,
                    ["restoredBackup"] = backup
                },
                exception);
            throw new DatabaseMigrationException(
                fromVersion,
                CurrentSchemaVersion,
                backup,
                exception);
        }
    }

    public async Task<DatabaseIntegrityResult> CheckIntegrityAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await SqliteDatabaseMaintenance.CheckIntegrityAsync(
            connection,
            cancellationToken);
    }

    private static async Task<int> GetSchemaVersionAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    private static async Task ApplyMigrationAsync(
        SqliteConnection connection,
        int version,
        CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var sqliteTransaction = (SqliteTransaction)transaction;
        switch (version)
        {
            case 1:
                await ExecuteScriptAsync(
                    connection,
                    BaseSchema,
                    cancellationToken,
                    sqliteTransaction);
                break;
            case 2:
                await EnsureColumnAsync(
                    connection,
                    "tracks",
                    "artwork_path",
                    "TEXT",
                    cancellationToken,
                    sqliteTransaction);
                break;
            case 3:
            {
                var hadSearchIndex = await ObjectExistsAsync(
                    connection,
                    "table",
                    "tracks_fts",
                    cancellationToken,
                    sqliteTransaction);
                await ExecuteScriptAsync(
                    connection,
                    SearchSchema,
                    cancellationToken,
                    sqliteTransaction);
                if (!hadSearchIndex)
                    await ExecuteScriptAsync(
                        connection,
                        "INSERT INTO tracks_fts(tracks_fts) VALUES('rebuild');",
                        cancellationToken,
                        sqliteTransaction);
                break;
            }
            case 4:
                await EnsureColumnAsync(
                    connection,
                    "tracks",
                    "is_missing",
                    "INTEGER NOT NULL DEFAULT 0",
                    cancellationToken,
                    sqliteTransaction);
                await ExecuteScriptAsync(
                    connection,
                    "CREATE INDEX IF NOT EXISTS idx_tracks_missing ON tracks(is_missing, path COLLATE NOCASE);",
                    cancellationToken,
                    sqliteTransaction);
                break;
            case 5:
                await EnsureCueColumnsAsync(
                    connection,
                    cancellationToken,
                    sqliteTransaction);
                break;
            case 6:
                await EnsureColumnAsync(
                    connection,
                    "tracks",
                    "chapters_json",
                    "TEXT NOT NULL DEFAULT '[]'",
                    cancellationToken,
                    sqliteTransaction);
                break;
            case 7:
                await EnsureMetadataColumnsAsync(connection, cancellationToken, sqliteTransaction);
                break;
            case 8:
                await ExecuteScriptAsync(connection, BookmarkSchema, cancellationToken, sqliteTransaction);
                break;
            case 9:
                await EnsureColumnAsync(
                    connection,
                    "tracks",
                    "lyrics_source",
                    "TEXT NOT NULL DEFAULT 'legacy'",
                    cancellationToken,
                    sqliteTransaction);
                break;
            default:
                throw new InvalidOperationException($"Unknown database migration {version}.");
        }
        await ExecuteScriptAsync(
            connection,
            $"PRAGMA user_version={version};",
            cancellationToken,
            sqliteTransaction);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task RepairRequiredSchemaObjectsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var sqliteTransaction = (SqliteTransaction)transaction;
        await EnsureColumnAsync(
            connection,
            "tracks",
            "artwork_path",
            "TEXT",
            cancellationToken,
            sqliteTransaction);
        await EnsureCueColumnsAsync(
            connection,
            cancellationToken,
            sqliteTransaction);
        await EnsureColumnAsync(
            connection,
            "tracks",
            "chapters_json",
            "TEXT NOT NULL DEFAULT '[]'",
            cancellationToken,
            sqliteTransaction);
        await EnsureColumnAsync(
            connection,
            "tracks",
            "is_missing",
            "INTEGER NOT NULL DEFAULT 0",
            cancellationToken,
            sqliteTransaction);
        await EnsureMetadataColumnsAsync(connection, cancellationToken, sqliteTransaction);
        await EnsureColumnAsync(
            connection,
            "tracks",
            "lyrics_source",
            "TEXT NOT NULL DEFAULT 'legacy'",
            cancellationToken,
            sqliteTransaction);
        await ExecuteScriptAsync(connection, BookmarkSchema, cancellationToken, sqliteTransaction);
        await ExecuteScriptAsync(
            connection,
            "CREATE INDEX IF NOT EXISTS idx_tracks_missing ON tracks(is_missing, path COLLATE NOCASE);",
            cancellationToken,
            sqliteTransaction);
        var hadSearchIndex = await ObjectExistsAsync(
            connection,
            "table",
            "tracks_fts",
            cancellationToken,
            sqliteTransaction);
        await ExecuteScriptAsync(
            connection,
            SearchSchema,
            cancellationToken,
            sqliteTransaction);
        if (!hadSearchIndex)
            await ExecuteScriptAsync(
                connection,
                "INSERT INTO tracks_fts(tracks_fts) VALUES('rebuild');",
                cancellationToken,
                sqliteTransaction);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<Track?> GetByPathAsync(string path, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        var physical = CanonicalPath.Physical(path);
        if (CanonicalPath.MissingPathAlias(physical) is { } alias)
        {
            command.CommandText = """
                SELECT * FROM tracks WHERE path COLLATE NOCASE IN ($path, $alias)
                ORDER BY CASE WHEN path=$path COLLATE NOCASE THEN 0 ELSE 1 END LIMIT 1
                """;
            command.Parameters.AddWithValue("$alias", alias);
        }
        else
            command.CommandText = "SELECT * FROM tracks WHERE path=$path COLLATE NOCASE LIMIT 1";
        command.Parameters.AddWithValue("$path", physical);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadTrack(reader) : null;
    }

    public async Task<IReadOnlyDictionary<string, Track>> GetByPathsAsync(
        IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new Dictionary<string, Track>(StringComparer.OrdinalIgnoreCase);
        if (paths.Count == 0) return result;
        var requests = paths.Select(path =>
        {
            var physical = CanonicalPath.Physical(path);
            return (Path: path, Physical: physical, Alias: CanonicalPath.MissingPathAlias(physical));
        }).ToArray();
        var tracks = new Dictionary<string, Track>(StringComparer.OrdinalIgnoreCase);

        await using var connection = await OpenAsync(cancellationToken);
        var keys = requests.Select(request => request.Physical).Concat(requests.Select(request => request.Alias).OfType<string>());
        foreach (var batch in keys.Distinct(StringComparer.Ordinal).Chunk(256))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var command = connection.CreateCommand();
            var names = new string[batch.Length];
            for (var index = 0; index < batch.Length; index++)
            {
                names[index] = $"$p{index}";
                command.Parameters.AddWithValue(names[index], batch[index]);
            }
            command.CommandText = $"SELECT * FROM tracks WHERE path COLLATE NOCASE IN ({string.Join(',', names)})";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var track = ReadTrack(reader);
                tracks[track.Path] = track;
            }
        }
        foreach (var request in requests)
            if (tracks.TryGetValue(request.Physical, out var track)
                || request.Alias is { } alias && tracks.TryGetValue(alias, out track))
                result[request.Path] = track;
        return result;
    }

    public async Task<IReadOnlyDictionary<string, LibraryFileStamp>> GetFileIndexAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM tracks";
        var count = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
        var index = new Dictionary<string, LibraryFileStamp>(count, StringComparer.OrdinalIgnoreCase);
        var artwork = new TrackStringPool();
        command.CommandText = "SELECT id, path, file_modified_at, file_size, artwork_path, is_missing FROM tracks";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            index[reader.GetString(1)] = new LibraryFileStamp(
                reader.GetInt64(0),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)),
                reader.GetInt64(3),
                reader.IsDBNull(4) ? null : artwork.Read(reader, 4),
                reader.GetInt32(5) != 0);
        return index;
    }

    public Task UpsertAsync(Track track, CancellationToken cancellationToken = default) =>
        UpsertBatchAsync([track], cancellationToken);

    public async Task UpsertBatchAsync(IReadOnlyCollection<Track> tracks, CancellationToken cancellationToken = default)
    {
        if (tracks.Count == 0) return;
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = UpsertSql;
        foreach (var track in tracks)
        {
            command.Parameters.Clear();
            AddTrackParameters(command, track);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<string>> GetActiveCueMediaPathsAsync(string cueSheetPath, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DISTINCT media_path COLLATE NOCASE FROM tracks
            WHERE cue_sheet_path=$cue COLLATE NOCASE AND media_path IS NOT NULL AND is_missing=0
            """;
        command.Parameters.AddWithValue("$cue", CanonicalPath.Physical(cueSheetPath));
        var result = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(reader.GetString(0));
        return result;
    }

    public async Task ReconcileCueSheetAsync(
        string cueSheetPath,
        IReadOnlyCollection<Track> tracks,
        CancellationToken cancellationToken = default)
    {
        var normalizedCue = CanonicalPath.Physical(cueSheetPath);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(
            cancellationToken);
        var sqliteTransaction = (SqliteTransaction)transaction;
        foreach (var track in tracks)
            await UpsertTrackAsync(
                connection,
                track,
                sqliteTransaction,
                cancellationToken);

        await using var stale = connection.CreateCommand();
        stale.Transaction = sqliteTransaction;
        stale.CommandText = """
            UPDATE tracks
            SET is_missing=1, updated_at=$now
            WHERE cue_sheet_path=$cue COLLATE NOCASE
              AND path NOT IN (SELECT value FROM json_each($retained))
            """;
        stale.Parameters.AddWithValue("$cue", normalizedCue);
        stale.Parameters.AddWithValue(
            "$retained",
            System.Text.Json.JsonSerializer.Serialize(
                tracks.Select(track => CanonicalPath.Physical(track.Path))));
        stale.Parameters.AddWithValue(
            "$now",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await stale.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task RemoveMissingAsync(IReadOnlyCollection<string> roots, CancellationToken cancellationToken = default)
    {
        if (roots.Count == 0) return;
        await using var connection = await OpenAsync(cancellationToken);
        await using var select = connection.CreateCommand();
        select.CommandText =
            "SELECT id, path, media_path, cue_sheet_path FROM tracks";
        var missing = new List<long>();
        await using (var reader = await select.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var path = reader.GetString(1);
                var mediaPath = reader.IsDBNull(2)
                    ? path
                    : reader.GetString(2);
                var cuePath = reader.IsDBNull(3)
                    ? null
                    : reader.GetString(3);
                if (roots.Any(root => IsWithin(path, root))
                    && (!File.Exists(mediaPath)
                        || cuePath is not null && !File.Exists(cuePath)))
                    missing.Add(reader.GetInt64(0));
            }
        }
        if (missing.Count == 0) return;
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var update = connection.CreateCommand();
        update.Transaction = (SqliteTransaction)transaction;
        update.CommandText = "UPDATE tracks SET is_missing=1, updated_at=$now WHERE id=$id";
        update.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var idParameter = update.Parameters.Add("$id", SqliteType.Integer);
        foreach (var id in missing)
        {
            idParameter.Value = id;
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task MarkMissingAsync(
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken = default)
    {
        if (paths.Count == 0) return;
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            UPDATE tracks
            SET is_missing=1, updated_at=$now
            WHERE path=$path COLLATE NOCASE
               OR media_path=$path COLLATE NOCASE
               OR cue_sheet_path=$path COLLATE NOCASE
            """;
        command.Parameters.AddWithValue(
            "$now",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var pathParameter = command.Parameters.Add("$path", SqliteType.Text);
        foreach (var path in paths)
        {
            pathParameter.Value = CanonicalPath.Physical(path);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task RelinkAsync(
        string previousPath,
        Track replacement,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var priorId = await FindTrackIdAsync(
            connection,
            previousPath,
            (SqliteTransaction)transaction,
            cancellationToken);
        if (priorId is null)
        {
            await UpsertTrackAsync(
                connection,
                replacement,
                (SqliteTransaction)transaction,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        await MergePathCollisionAsync(
            connection,
            priorId.Value,
            replacement.Path,
            (SqliteTransaction)transaction,
            cancellationToken);
        await UpdateRelinkedTrackAsync(
            connection,
            priorId.Value,
            replacement,
            (SqliteTransaction)transaction,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task RelinkMissingAsync(
        long trackId,
        Track replacement,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(trackId);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await MergePathCollisionAsync(
            connection,
            trackId,
            replacement.Path,
            (SqliteTransaction)transaction,
            cancellationToken);
        await UpdateRelinkedTrackAsync(
            connection,
            trackId,
            replacement,
            (SqliteTransaction)transaction,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task RemoveTracksAsync(
        IReadOnlyCollection<long> trackIds,
        CancellationToken cancellationToken = default)
    {
        if (trackIds.Count == 0) return;
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = "DELETE FROM tracks WHERE id=$id";
        var idParameter = command.Parameters.Add("$id", SqliteType.Integer);
        foreach (var id in trackIds.Where(id => id > 0).Distinct())
        {
            idParameter.Value = id;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Track>> GetMissingAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {BrowseColumnsSql} FROM {BrowseRowsSql}
            WHERE is_missing=1
            ORDER BY path COLLATE NOCASE
            """;
        return await ReadManyAsync(command, cancellationToken, includeLyrics: false);
    }

    public async Task<long> CountUnderRootAsync(
        string root,
        CancellationToken cancellationToken = default)
    {
        var normalized = CanonicalPath.Physical(root)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT COUNT(*) FROM {BrowseRowsSql}
            WHERE is_missing=0
              AND (path=$root COLLATE NOCASE OR path LIKE $prefix ESCAPE '\' COLLATE NOCASE)
            """;
        command.Parameters.AddWithValue("$root", normalized);
        command.Parameters.AddWithValue(
            "$prefix",
            EscapeLike(normalized + Path.DirectorySeparatorChar) + "%");
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
    }

    public async Task<IReadOnlyList<Track>> SearchAsync(string query, int limit = 250, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 5000));
        if (string.IsNullOrWhiteSpace(query))
        {
            command.CommandText = $"SELECT {BrowseColumnsSql} FROM {BrowseRowsSql} ORDER BY album_artist, album, disc_number, track_number, title LIMIT $limit";
        }
        else
        {
            command.CommandText = $"""
                SELECT {BrowseColumnsPrefixedSql} FROM tracks_fts
                JOIN {BrowseRowsSql} t ON t.id = tracks_fts.rowid
                WHERE tracks_fts MATCH $query
                ORDER BY bm25(tracks_fts, 8.0, 5.0, 4.0, 3.0, 2.0, 1.0, 1.0), t.title COLLATE NOCASE
                LIMIT $limit
                """;
            command.Parameters.AddWithValue("$query", BuildSearchExpression(query));
        }
        return await ReadManyAsync(command, cancellationToken, includeLyrics: false);
    }

    public async Task<IReadOnlyList<Track>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {BrowseColumnsSql} FROM {BrowseRowsSql} ORDER BY album_artist COLLATE NOCASE, album COLLATE NOCASE, disc_number, track_number, title COLLATE NOCASE";
        return await ReadManyAsync(command, cancellationToken, includeLyrics: false);
    }

    public async Task<IReadOnlyList<Track>> SearchStructuredAsync(LibrarySearchQuery query, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        var conditions = new List<string>();
        var textFilters = new List<SearchClause>();
        var remaining = new List<SearchClause>();
        foreach (var clause in query.Clauses)
        {
            if (clause.Field is "artist" or "album" or "title" or "genre" or "comment" or "codec" or "filename" or "source")
            {
                textFilters.Add(clause);
                continue;
            }
            remaining.Add(clause);
            var parameter = $"$filter{conditions.Count}";
            string? comparison = null;
            object? value = null;
            if (clause is { Field: "year" or "rating", Number: int number })
            {
                var op = clause.Value switch
                {
                    ['>', '=', ..] => ">=",
                    ['<', '=', ..] => "<=",
                    ['>', ..] => ">",
                    ['<', ..] => "<",
                    _ => "="
                };
                comparison = $"{(clause.Field == "year" ? "year" : "rating")}{op}{parameter}";
                value = number;
            }
            else if (clause.Field == "loved")
            {
                comparison = $"(loved <> 0) = {parameter}";
                value = clause.Value is "true" or "1" or "yes" ? 1 : 0;
            }
            if (comparison is null) continue;
            conditions.Add(clause.IsNegative ? $"NOT ({comparison})" : comparison);
            command.Parameters.AddWithValue(parameter, value!);
        }

        command.CommandText = $"SELECT {BrowseColumnsSql} FROM {BrowseRowsSql}"
            + (conditions.Count == 0 ? "" : $" WHERE {string.Join(" AND ", conditions)}")
            + " ORDER BY album_artist COLLATE NOCASE, album COLLATE NOCASE, disc_number, track_number, title COLLATE NOCASE";
        var residual = query with { Clauses = remaining };
        var predicate = query.FreeTerms.Count == 0 && remaining.Count == 0 ? null : residual.CreateMatcher();
        return await ReadManyAsync(command, cancellationToken, predicate, includeLyrics: false, textFilters: textFilters.ToArray());
    }

    public async Task<IReadOnlyList<Track>> GetRecentlyAddedAsync(int limit = 100, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {BrowseColumnsSql} FROM {BrowseRowsSql} ORDER BY added_at DESC LIMIT $limit";
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 5000));
        return await ReadManyAsync(command, cancellationToken, includeLyrics: false);
    }

    public async Task<LibraryStats> GetStatsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*), COUNT(DISTINCT NULLIF(album, '')), COUNT(DISTINCT NULLIF(artist, '')), COALESCE(SUM(duration_ms), 0) FROM {BrowseRowsSql} WHERE is_missing=0";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new LibraryStats(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), TimeSpan.FromMilliseconds(reader.GetInt64(3)));
    }

    public Task SetRatingAsync(long trackId, int rating, bool loved, CancellationToken cancellationToken = default) =>
        ExecuteAsync("UPDATE tracks SET rating=$rating, loved=$loved WHERE id=$id", [("$rating", Math.Clamp(rating, 0, 5)), ("$loved", loved ? 1 : 0), ("$id", trackId)], cancellationToken);

    public Task RecordPlayAsync(long trackId, CancellationToken cancellationToken = default) =>
        ExecuteAsync("UPDATE tracks SET play_count=play_count+1, last_played_at=$now WHERE id=$id", [("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("$id", trackId)], cancellationToken);

    public Task SaveBookmarkAsync(long trackId, TimeSpan position, CancellationToken cancellationToken = default) =>
        ExecuteAsync("INSERT INTO bookmarks(track_id, position_ms, updated_at) VALUES($id,$position,$now) ON CONFLICT(track_id) DO UPDATE SET position_ms=excluded.position_ms, updated_at=excluded.updated_at", [("$id", trackId), ("$position", (long)position.TotalMilliseconds), ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())], cancellationToken);

    public async Task<TimeSpan?> GetBookmarkAsync(long trackId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT position_ms FROM bookmarks WHERE track_id=$id";
        command.Parameters.AddWithValue("$id", trackId);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is long milliseconds ? TimeSpan.FromMilliseconds(milliseconds) : null;
    }

    public async Task<IReadOnlyList<PlaybackBookmark>> GetBookmarksAsync(long trackId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,track_id,name,position_ms,created_at,updated_at FROM track_bookmarks WHERE track_id=$id ORDER BY position_ms,id";
        command.Parameters.AddWithValue("$id", trackId);
        var result = new List<PlaybackBookmark>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new PlaybackBookmark(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                TimeSpan.FromMilliseconds(reader.GetInt64(3)),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4)),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5))));
        return result;
    }

    public async Task<PlaybackBookmark> CreateBookmarkAsync(long trackId, string name, TimeSpan position, CancellationToken cancellationToken = default)
    {
        var normalizedName = NormalizeBookmarkName(name);
        var now = DateTimeOffset.UtcNow;
        var milliseconds = Math.Max(0L, (long)position.TotalMilliseconds);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO track_bookmarks(track_id,name,position_ms,created_at,updated_at) VALUES($track,$name,$position,$now,$now); SELECT last_insert_rowid();";
        command.Parameters.AddWithValue("$track", trackId);
        command.Parameters.AddWithValue("$name", normalizedName);
        command.Parameters.AddWithValue("$position", milliseconds);
        command.Parameters.AddWithValue("$now", now.ToUnixTimeMilliseconds());
        var id = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
        return new PlaybackBookmark(id, trackId, normalizedName, TimeSpan.FromMilliseconds(milliseconds), now, now);
    }

    public Task RenameBookmarkAsync(long bookmarkId, string name, CancellationToken cancellationToken = default) =>
        ExecuteAsync(
            "UPDATE track_bookmarks SET name=$name,updated_at=$now WHERE id=$id",
            [("$name", NormalizeBookmarkName(name)), ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("$id", bookmarkId)],
            cancellationToken);

    public Task DeleteBookmarkAsync(long bookmarkId, CancellationToken cancellationToken = default) =>
        ExecuteAsync("DELETE FROM track_bookmarks WHERE id=$id", [("$id", bookmarkId)], cancellationToken);

    public async Task<StoredTrackLyrics?> GetLyricsAsync(string path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT lyrics, lyrics_source FROM tracks WHERE path = $path COLLATE NOCASE LIMIT 1";
        command.Parameters.AddWithValue("$path", CanonicalPath.Physical(path));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new StoredTrackLyrics(
            reader.GetString(0),
            ParseLyricsOrigin(reader.IsDBNull(1) ? null : reader.GetString(1)));
    }

    public Task UpdateTrackLyricsAsync(string path, string lyrics, LyricsOrigin source, CancellationToken cancellationToken = default) =>
        ExecuteAsync(
            "UPDATE tracks SET lyrics=$lyrics, lyrics_source=$lyrics_source, updated_at=$now WHERE path=$path COLLATE NOCASE",
            [
                ("$path", CanonicalPath.Physical(path)),
                ("$lyrics", lyrics ?? ""),
                ("$lyrics_source", FormatLyricsOrigin(source)),
                ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            ],
            cancellationToken);

    private static string NormalizeBookmarkName(string name)
    {
        var normalized = string.IsNullOrWhiteSpace(name) ? "Bookmark" : name.Trim();
        return normalized[..Math.Min(80, normalized.Length)];
    }

    private async Task ExecuteAsync(string sql, IEnumerable<(string Name, object Value)> parameters, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        await command.ExecuteNonQueryAsync(cancellationToken);
        return connection;
    }

    internal static Task<IReadOnlyList<Track>> ReadManyAsync(
        SqliteCommand command, CancellationToken cancellationToken, Func<Track, bool>? predicate = null) =>
        ReadManyAsync(command, cancellationToken, predicate, includeLyrics: true);

    internal static async Task<IReadOnlyList<Track>> ReadManyAsync(
        SqliteCommand command, CancellationToken cancellationToken, Func<Track, bool>? predicate = null,
        bool includeLyrics = true, SearchClause[]? textFilters = null)
    {
        var tracks = new List<Track>();
        var strings = new TrackStringPool();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            SearchColumns columns = default;
            if (textFilters is { Length: > 0 } && !columns.Matches(reader, strings, textFilters)) continue;
            var track = ReadTrack(reader, strings, includeLyrics, columns);
            if (predicate is null || predicate(track)) tracks.Add(track);
        }
        return tracks;
    }

    internal static Track ReadTrack(SqliteDataReader r, bool includeLyrics = true) => ReadTrack(r, null, includeLyrics);

    // Read only the columns needed to reject a row. Cache them for hydration so
    // broad searches still read each value at most once, in the original SQL order.
    private struct SearchColumns
    {
        public string? Artist, AlbumArtist, Title, Album, Genre, Comment, Path, Codec;

        public bool Matches(SqliteDataReader reader, TrackStringPool strings, SearchClause[] filters)
        {
            foreach (var clause in filters)
            {
                var matches = clause.Field switch
                {
                    "artist" => clause.MatchesTextField(Artist ??= Pooled(reader, "artist", strings),
                        AlbumArtist ??= Pooled(reader, "album_artist", strings)),
                    "title" => clause.MatchesTextField(Title ??= reader.GetString(reader.GetOrdinal("title"))),
                    "album" => clause.MatchesTextField(Album ??= Pooled(reader, "album", strings)),
                    "genre" => clause.MatchesTextField(Genre ??= Pooled(reader, "genre", strings)),
                    "comment" => clause.MatchesTextField(Comment ??= reader.GetString(reader.GetOrdinal("comment"))),
                    "source" or "filename" => clause.MatchesTextField(Path ??= reader.GetString(reader.GetOrdinal("path"))),
                    "codec" => clause.MatchesTextField(Codec ??= Pooled(reader, "codec", strings)),
                    _ => throw new InvalidOperationException("Unsupported search column.")
                };
                if (!matches) return false;
            }
            return true;
        }
    }

    private static Track ReadTrack(SqliteDataReader r, TrackStringPool? strings, bool includeLyrics, in SearchColumns columns = default) => new()
    {
        Id = r.GetInt64(r.GetOrdinal("id")), Path = columns.Path ?? r.GetString(r.GetOrdinal("path")), Title = columns.Title ?? r.GetString(r.GetOrdinal("title")),
        MediaPath = PooledNullable(r, "media_path", strings), CueSheetPath = PooledNullable(r, "cue_sheet_path", strings), SegmentStart = TimeSpan.FromMilliseconds(r.GetInt64(r.GetOrdinal("segment_start_ms"))), SegmentEnd = NullableMilliseconds(r, "segment_end_ms"),
        Artist = columns.Artist ?? Pooled(r, "artist", strings), ArtistSort = Pooled(r, "artist_sort", strings),
        AlbumArtist = columns.AlbumArtist ?? Pooled(r, "album_artist", strings), AlbumArtistSort = Pooled(r, "album_artist_sort", strings),
        Album = columns.Album ?? Pooled(r, "album", strings), AlbumSort = Pooled(r, "album_sort", strings),
        Genre = columns.Genre ?? Pooled(r, "genre", strings), Comment = columns.Comment ?? r.GetString(r.GetOrdinal("comment")),
        Grouping = Pooled(r, "grouping", strings), Composer = Pooled(r, "composer", strings), Conductor = Pooled(r, "conductor", strings), ReleaseType = Pooled(r, "release_type", strings), IsCompilation = r.GetInt32(r.GetOrdinal("is_compilation")) != 0,
        Year = r.GetInt32(r.GetOrdinal("year")), TrackNumber = r.GetInt32(r.GetOrdinal("track_number")), DiscNumber = r.GetInt32(r.GetOrdinal("disc_number")), Duration = TimeSpan.FromMilliseconds(r.GetInt64(r.GetOrdinal("duration_ms"))),
        Bitrate = r.GetInt32(r.GetOrdinal("bitrate")), SampleRate = r.GetInt32(r.GetOrdinal("sample_rate")), BitsPerSample = r.GetInt32(r.GetOrdinal("bits_per_sample")), Channels = r.GetInt32(r.GetOrdinal("channels")), Codec = columns.Codec ?? Pooled(r, "codec", strings),
        ReplayGainTrackDb = NullableDouble(r, "replaygain_track"), ReplayGainAlbumDb = NullableDouble(r, "replaygain_album"), ReplayPeak = NullableDouble(r, "replay_peak"), Rating = r.GetInt32(r.GetOrdinal("rating")), IsLoved = r.GetInt32(r.GetOrdinal("loved")) != 0,
        PlayCount = r.GetInt64(r.GetOrdinal("play_count")), LastPlayedAt = NullableDate(r, "last_played_at"), AddedAt = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(r.GetOrdinal("added_at"))), FileModifiedAt = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(r.GetOrdinal("file_modified_at"))), FileSize = r.GetInt64(r.GetOrdinal("file_size")), ArtworkPath = PooledNullable(r, "artwork_path", strings),
        Lyrics = includeLyrics ? r.GetString(r.GetOrdinal("lyrics")) : "",
        LyricsSource = ParseLyricsOrigin(PooledNullable(r, "lyrics_source", strings)),
        HasLoadedLyrics = includeLyrics,
        Chapters = DeserializeChapters(r.GetString(r.GetOrdinal("chapters_json"))),
        IsMissing = r.GetInt32(r.GetOrdinal("is_missing")) != 0
    };

    internal static string FormatLyricsOrigin(LyricsOrigin source) => source switch
    {
        LyricsOrigin.Embedded => "embedded",
        LyricsOrigin.None => "none",
        _ => "legacy"
    };

    internal static LyricsOrigin ParseLyricsOrigin(string? value) => value?.ToLowerInvariant() switch
    {
        "embedded" => LyricsOrigin.Embedded,
        "none" => LyricsOrigin.None,
        _ => LyricsOrigin.Legacy
    };

    private static double? NullableDouble(SqliteDataReader r, string name) { var i = r.GetOrdinal(name); return r.IsDBNull(i) ? null : r.GetDouble(i); }
    private static DateTimeOffset? NullableDate(SqliteDataReader r, string name) { var i = r.GetOrdinal(name); return r.IsDBNull(i) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(i)); }
    private static string? NullableString(SqliteDataReader r, string name) { var i = r.GetOrdinal(name); return r.IsDBNull(i) ? null : r.GetString(i); }
    private static string Pooled(SqliteDataReader reader, string name, TrackStringPool? pool)
    {
        var ordinal = reader.GetOrdinal(name);
        return pool is not null ? pool.Read(reader, ordinal) : reader.GetString(ordinal);
    }
    private static string? PooledNullable(SqliteDataReader reader, string name, TrackStringPool? pool)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : pool is not null ? pool.Read(reader, ordinal) : reader.GetString(ordinal);
    }
    private static TimeSpan? NullableMilliseconds(SqliteDataReader r, string name) { var i = r.GetOrdinal(name); return r.IsDBNull(i) ? null : TimeSpan.FromMilliseconds(r.GetInt64(i)); }
    private static IReadOnlyList<AudioChapter> DeserializeChapters(string json)
    {
        if (json == "[]") return [];
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<AudioChapter[]>(json) ?? [];
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    private sealed class TrackStringPool
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

        public string Read(SqliteDataReader reader, int ordinal)
        {
            if (reader.Handle is { } statement)
            {
                var text = SQLitePCL.raw.sqlite3_column_text(statement, ordinal);
                var length = SQLitePCL.raw.sqlite3_column_bytes(statement, ordinal);
                ref readonly byte first = ref text.GetPinnableReference();
                if ((uint)length <= 512 && !Unsafe.IsNullRef(in first))
                {
                    if (length == 0) return string.Empty;
                    // SQLite owns this buffer until the statement advances. The span never leaves this read.
                    var bytes = MemoryMarshal.CreateReadOnlySpan(in first, length);
                    Span<char> chars = stackalloc char[length];
                    return Share(chars[..Encoding.UTF8.GetChars(bytes, chars)]);
                }
            }

            var value = reader.GetString(ordinal);
            if (value.Length == 0) return string.Empty;
            if (_values.TryGetValue(value, out var existing)) return existing;
            if (_values.Count < 16_384) _values.Add(value, value);
            return value;
        }

        private string Share(ReadOnlySpan<char> value)
        {
            if (_values.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(value, out var existing))
                return existing;
            var decoded = new string(value);
            if (_values.Count < 16_384) _values.Add(decoded, decoded);
            return decoded;
        }
    }

    private static async Task<long?> FindTrackIdAsync(
        SqliteConnection connection,
        string path,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT id FROM tracks
            WHERE path=$path COLLATE NOCASE
            LIMIT 1
            """;
        command.Parameters.AddWithValue("$path", CanonicalPath.Physical(path));
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? null : Convert.ToInt64(value);
    }

    private static async Task UpsertTrackAsync(
        SqliteConnection connection,
        Track track,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = UpsertSql;
        AddTrackParameters(command, track);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task MergePathCollisionAsync(
        SqliteConnection connection,
        long retainedId,
        string replacementPath,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        var collisionId = await FindTrackIdAsync(
            connection,
            replacementPath,
            transaction,
            cancellationToken);
        if (collisionId is null || collisionId == retainedId) return;

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR IGNORE INTO playlist_tracks(playlist_id,track_id,position)
            SELECT playlist_id,$retained,position
            FROM playlist_tracks
            WHERE track_id=$collision;

            INSERT OR IGNORE INTO bookmarks(track_id,position_ms,updated_at)
            SELECT $retained,position_ms,updated_at
            FROM bookmarks
            WHERE track_id=$collision;

            UPDATE track_bookmarks
            SET track_id=$retained
            WHERE track_id=$collision
              AND NOT EXISTS (
                  SELECT 1 FROM track_bookmarks existing
                  WHERE existing.track_id=$retained
                    AND existing.name=track_bookmarks.name
                    AND existing.position_ms=track_bookmarks.position_ms
              );

            DELETE FROM tracks WHERE id=$collision;
            """;
        command.Parameters.AddWithValue("$retained", retainedId);
        command.Parameters.AddWithValue("$collision", collisionId.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpdateRelinkedTrackAsync(
        SqliteConnection connection,
        long trackId,
        Track track,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE tracks SET
              path=$path,title=$title,artist=$artist,artist_sort=$artist_sort,album_artist=$album_artist,album_artist_sort=$album_artist_sort,
              media_path=$media_path,cue_sheet_path=$cue_sheet_path,
              segment_start_ms=$segment_start_ms,segment_end_ms=$segment_end_ms,
              album=$album,album_sort=$album_sort,genre=$genre,comment=$comment,grouping=$grouping,composer=$composer,conductor=$conductor,release_type=$release_type,is_compilation=$is_compilation,year=$year,
              track_number=$track_number,disc_number=$disc_number,
              duration_ms=$duration_ms,bitrate=$bitrate,sample_rate=$sample_rate,
              bits_per_sample=$bits_per_sample,channels=$channels,codec=$codec,
              replaygain_track=$replaygain_track,replaygain_album=$replaygain_album,
              replay_peak=$replay_peak,file_modified_at=$file_modified_at,
              file_size=$file_size,artwork_path=$artwork_path,
              lyrics = CASE WHEN $lyrics_loaded = 1 THEN $lyrics ELSE lyrics END,
              lyrics_source = CASE WHEN $lyrics_loaded = 1 THEN $lyrics_source ELSE lyrics_source END,
              chapters_json=$chapters_json,
              is_missing=0,updated_at=$now
            WHERE id=$id
            """;
        AddTrackParameters(command, track);
        command.Parameters.AddWithValue("$id", trackId);
        var changed = await command.ExecuteNonQueryAsync(cancellationToken);
        if (changed == 0)
            throw new InvalidOperationException(
                $"Library track {trackId} no longer exists.");
    }

    private static void AddTrackParameters(SqliteCommand c, Track t)
    {
        var values = new Dictionary<string, object?>
        {
            ["$path"] = CanonicalPath.Physical(t.Path), ["$media_path"] = t.MediaPath is null ? null : CanonicalPath.Physical(t.MediaPath), ["$cue_sheet_path"] = t.CueSheetPath is null ? null : CanonicalPath.Physical(t.CueSheetPath), ["$segment_start_ms"] = (long)t.SegmentStart.TotalMilliseconds, ["$segment_end_ms"] = t.SegmentEnd is null ? null : (long)t.SegmentEnd.Value.TotalMilliseconds, ["$title"] = t.Title, ["$artist"] = t.Artist, ["$album_artist"] = t.AlbumArtist, ["$album"] = t.Album, ["$genre"] = t.Genre, ["$comment"] = t.Comment,
            ["$artist_sort"] = t.ArtistSort, ["$album_artist_sort"] = t.AlbumArtistSort, ["$album_sort"] = t.AlbumSort, ["$grouping"] = t.Grouping, ["$composer"] = t.Composer, ["$conductor"] = t.Conductor, ["$release_type"] = t.ReleaseType, ["$is_compilation"] = t.IsCompilation ? 1 : 0,
            ["$year"] = t.Year, ["$track_number"] = t.TrackNumber, ["$disc_number"] = t.DiscNumber, ["$duration_ms"] = (long)t.Duration.TotalMilliseconds, ["$bitrate"] = t.Bitrate, ["$sample_rate"] = t.SampleRate,
            ["$bits_per_sample"] = t.BitsPerSample, ["$channels"] = t.Channels, ["$codec"] = t.Codec, ["$replaygain_track"] = t.ReplayGainTrackDb, ["$replaygain_album"] = t.ReplayGainAlbumDb,
            ["$replay_peak"] = t.ReplayPeak, ["$rating"] = t.Rating, ["$loved"] = t.IsLoved ? 1 : 0, ["$play_count"] = t.PlayCount, ["$last_played_at"] = t.LastPlayedAt?.ToUnixTimeMilliseconds(),
            ["$file_modified_at"] = t.FileModifiedAt.ToUnixTimeMilliseconds(), ["$file_size"] = t.FileSize, ["$artwork_path"] = t.ArtworkPath, ["$lyrics"] = t.Lyrics, ["$lyrics_source"] = FormatLyricsOrigin(t.LyricsSource), ["$lyrics_loaded"] = t.HasLoadedLyrics ? 1 : 0, ["$chapters_json"] = System.Text.Json.JsonSerializer.Serialize(t.Chapters), ["$now"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
        foreach (var (name, value) in values) c.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    private static string BuildSearchExpression(string query)
    {
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(term => $"\"{term.Replace("\"", "\"\"")}\"*");
        return string.Join(" AND ", terms);
    }

    private static string EscapeLike(string value) =>
        value.Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("%", @"\%", StringComparison.Ordinal)
            .Replace("_", @"\_", StringComparison.Ordinal);

    private static bool IsWithin(string path, string root)
    {
        var relative = Path.GetRelativePath(
            CanonicalPath.Physical(root),
            CanonicalPath.Physical(path));
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar) && !Path.IsPathRooted(relative);
    }

    private static async Task<bool> ObjectExistsAsync(
        SqliteConnection connection,
        string type,
        string name,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type=$type AND name=$name)";
        command.Parameters.AddWithValue("$type", type);
        command.Parameters.AddWithValue("$name", name);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) != 0;
    }

    private static async Task ExecuteScriptAsync(
        SqliteConnection connection,
        string script,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = script;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task EnsureColumnAsync(
        SqliteConnection connection,
        string table,
        string column,
        string declaration,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        await using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = $"PRAGMA table_info({table})";
        await using (var reader = await query.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                if (reader.GetString(1).Equals(column, StringComparison.OrdinalIgnoreCase)) return;
        await using var alter = connection.CreateCommand();
        alter.Transaction = transaction;
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {declaration}";
        await alter.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task EnsureCueColumnsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken,
        SqliteTransaction transaction)
    {
        await EnsureColumnAsync(connection, "tracks", "media_path", "TEXT", cancellationToken, transaction);
        await EnsureColumnAsync(connection, "tracks", "cue_sheet_path", "TEXT", cancellationToken, transaction);
        await EnsureColumnAsync(connection, "tracks", "segment_start_ms", "INTEGER NOT NULL DEFAULT 0", cancellationToken, transaction);
        await EnsureColumnAsync(connection, "tracks", "segment_end_ms", "INTEGER", cancellationToken, transaction);
        await ExecuteScriptAsync(
            connection,
            "CREATE INDEX IF NOT EXISTS idx_tracks_cue_sheet ON tracks(cue_sheet_path COLLATE NOCASE); CREATE INDEX IF NOT EXISTS idx_tracks_media_path ON tracks(media_path COLLATE NOCASE);",
            cancellationToken,
            transaction);
    }

    private static async Task EnsureMetadataColumnsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken,
        SqliteTransaction transaction)
    {
        await EnsureColumnAsync(connection, "tracks", "artist_sort", "TEXT NOT NULL DEFAULT ''", cancellationToken, transaction);
        await EnsureColumnAsync(connection, "tracks", "album_artist_sort", "TEXT NOT NULL DEFAULT ''", cancellationToken, transaction);
        await EnsureColumnAsync(connection, "tracks", "album_sort", "TEXT NOT NULL DEFAULT ''", cancellationToken, transaction);
        await EnsureColumnAsync(connection, "tracks", "grouping", "TEXT NOT NULL DEFAULT ''", cancellationToken, transaction);
        await EnsureColumnAsync(connection, "tracks", "composer", "TEXT NOT NULL DEFAULT ''", cancellationToken, transaction);
        await EnsureColumnAsync(connection, "tracks", "conductor", "TEXT NOT NULL DEFAULT ''", cancellationToken, transaction);
        await EnsureColumnAsync(connection, "tracks", "release_type", "TEXT NOT NULL DEFAULT ''", cancellationToken, transaction);
        await EnsureColumnAsync(connection, "tracks", "is_compilation", "INTEGER NOT NULL DEFAULT 0", cancellationToken, transaction);
        await EnsureColumnAsync(connection, "playlists", "description", "TEXT NOT NULL DEFAULT ''", cancellationToken, transaction);
        await EnsureColumnAsync(connection, "playlists", "cover_path", "TEXT", cancellationToken, transaction);
    }

    internal const string BaseSchema = """
        CREATE TABLE IF NOT EXISTS tracks(
          id INTEGER PRIMARY KEY, path TEXT NOT NULL COLLATE NOCASE UNIQUE, media_path TEXT, cue_sheet_path TEXT, segment_start_ms INTEGER NOT NULL DEFAULT 0, segment_end_ms INTEGER, title TEXT NOT NULL, artist TEXT NOT NULL DEFAULT '', album_artist TEXT NOT NULL DEFAULT '', album TEXT NOT NULL DEFAULT '', genre TEXT NOT NULL DEFAULT '', comment TEXT NOT NULL DEFAULT '',
          year INTEGER NOT NULL DEFAULT 0, track_number INTEGER NOT NULL DEFAULT 0, disc_number INTEGER NOT NULL DEFAULT 0, duration_ms INTEGER NOT NULL DEFAULT 0, bitrate INTEGER NOT NULL DEFAULT 0, sample_rate INTEGER NOT NULL DEFAULT 0,
          bits_per_sample INTEGER NOT NULL DEFAULT 0, channels INTEGER NOT NULL DEFAULT 0, codec TEXT NOT NULL DEFAULT '', replaygain_track REAL, replaygain_album REAL, replay_peak REAL, rating INTEGER NOT NULL DEFAULT 0, loved INTEGER NOT NULL DEFAULT 0,
          play_count INTEGER NOT NULL DEFAULT 0, last_played_at INTEGER, file_modified_at INTEGER NOT NULL, file_size INTEGER NOT NULL, artwork_path TEXT, lyrics TEXT NOT NULL DEFAULT '', lyrics_source TEXT NOT NULL DEFAULT 'legacy', chapters_json TEXT NOT NULL DEFAULT '[]', is_missing INTEGER NOT NULL DEFAULT 0, added_at INTEGER NOT NULL, updated_at INTEGER NOT NULL,
          artist_sort TEXT NOT NULL DEFAULT '', album_artist_sort TEXT NOT NULL DEFAULT '', album_sort TEXT NOT NULL DEFAULT '', grouping TEXT NOT NULL DEFAULT '', composer TEXT NOT NULL DEFAULT '', conductor TEXT NOT NULL DEFAULT '', release_type TEXT NOT NULL DEFAULT '', is_compilation INTEGER NOT NULL DEFAULT 0);
        CREATE INDEX IF NOT EXISTS idx_tracks_artist ON tracks(artist COLLATE NOCASE); CREATE INDEX IF NOT EXISTS idx_tracks_album ON tracks(album COLLATE NOCASE); CREATE INDEX IF NOT EXISTS idx_tracks_added ON tracks(added_at DESC);
        CREATE TABLE IF NOT EXISTS bookmarks(track_id INTEGER PRIMARY KEY REFERENCES tracks(id) ON DELETE CASCADE, position_ms INTEGER NOT NULL, updated_at INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS track_bookmarks(id INTEGER PRIMARY KEY, track_id INTEGER NOT NULL REFERENCES tracks(id) ON DELETE CASCADE, name TEXT NOT NULL, position_ms INTEGER NOT NULL, created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS idx_track_bookmarks_track_position ON track_bookmarks(track_id,position_ms);
        CREATE TABLE IF NOT EXISTS playlists(id INTEGER PRIMARY KEY, name TEXT NOT NULL, kind TEXT NOT NULL DEFAULT 'manual', rules_json TEXT, description TEXT NOT NULL DEFAULT '', cover_path TEXT, created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS playlist_tracks(playlist_id INTEGER NOT NULL REFERENCES playlists(id) ON DELETE CASCADE, track_id INTEGER NOT NULL REFERENCES tracks(id) ON DELETE CASCADE, position INTEGER NOT NULL, PRIMARY KEY(playlist_id, track_id));
        CREATE INDEX IF NOT EXISTS idx_playlist_tracks_order ON playlist_tracks(playlist_id, position);
        """;

    internal const string BookmarkSchema = """
        CREATE TABLE IF NOT EXISTS track_bookmarks(
          id INTEGER PRIMARY KEY,
          track_id INTEGER NOT NULL REFERENCES tracks(id) ON DELETE CASCADE,
          name TEXT NOT NULL,
          position_ms INTEGER NOT NULL,
          created_at INTEGER NOT NULL,
          updated_at INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS idx_track_bookmarks_track_position ON track_bookmarks(track_id,position_ms);
        """;

    internal const string SearchSchema = """
        CREATE VIRTUAL TABLE IF NOT EXISTS tracks_fts USING fts5(title, artist, album, album_artist, genre, path, comment, content='tracks', content_rowid='id', tokenize='unicode61 remove_diacritics 2', prefix='2 3 4');
        CREATE TRIGGER IF NOT EXISTS tracks_ai AFTER INSERT ON tracks BEGIN
          INSERT INTO tracks_fts(rowid,title,artist,album,album_artist,genre,path,comment) VALUES(new.id,new.title,new.artist,new.album,new.album_artist,new.genre,new.path,new.comment);
        END;
        CREATE TRIGGER IF NOT EXISTS tracks_ad AFTER DELETE ON tracks BEGIN
          INSERT INTO tracks_fts(tracks_fts,rowid,title,artist,album,album_artist,genre,path,comment) VALUES('delete',old.id,old.title,old.artist,old.album,old.album_artist,old.genre,old.path,old.comment);
        END;
        CREATE TRIGGER IF NOT EXISTS tracks_au AFTER UPDATE ON tracks BEGIN
          INSERT INTO tracks_fts(tracks_fts,rowid,title,artist,album,album_artist,genre,path,comment) VALUES('delete',old.id,old.title,old.artist,old.album,old.album_artist,old.genre,old.path,old.comment);
          INSERT INTO tracks_fts(rowid,title,artist,album,album_artist,genre,path,comment) VALUES(new.id,new.title,new.artist,new.album,new.album_artist,new.genre,new.path,new.comment);
        END;
        """;

    // A newly added sheet can split an already-rated image. Keep its raw row and
    // explicit playlist/bookmark references; suppress only that full-length browse
    // result while active CUE entries cover it. No state needs moving or deleting.
    internal const string BrowseRowsSql = """
        (SELECT b.* FROM tracks b WHERE b.path NOT IN (
             SELECT DISTINCT media_path COLLATE NOCASE FROM tracks
             WHERE media_path COLLATE NOCASE IS NOT NULL AND cue_sheet_path IS NOT NULL AND is_missing=0))
        """;

    internal const string BrowseColumnsSql =
        "id,path,media_path,cue_sheet_path,segment_start_ms,segment_end_ms,title,artist,artist_sort,album_artist,album_artist_sort,album,album_sort,genre,comment,grouping,composer,conductor,release_type,is_compilation,year,track_number,disc_number,duration_ms,bitrate,sample_rate,bits_per_sample,channels,codec,replaygain_track,replaygain_album,replay_peak,rating,loved,play_count,last_played_at,file_modified_at,file_size,artwork_path,lyrics_source,chapters_json,is_missing,added_at,updated_at";

    internal const string BrowseColumnsPrefixedSql =
        "t.id,t.path,t.media_path,t.cue_sheet_path,t.segment_start_ms,t.segment_end_ms,t.title,t.artist,t.artist_sort,t.album_artist,t.album_artist_sort,t.album,t.album_sort,t.genre,t.comment,t.grouping,t.composer,t.conductor,t.release_type,t.is_compilation,t.year,t.track_number,t.disc_number,t.duration_ms,t.bitrate,t.sample_rate,t.bits_per_sample,t.channels,t.codec,t.replaygain_track,t.replaygain_album,t.replay_peak,t.rating,t.loved,t.play_count,t.last_played_at,t.file_modified_at,t.file_size,t.artwork_path,t.lyrics_source,t.chapters_json,t.is_missing,t.added_at,t.updated_at";

    private const string UpsertSql = """
        INSERT INTO tracks(path,media_path,cue_sheet_path,segment_start_ms,segment_end_ms,title,artist,artist_sort,album_artist,album_artist_sort,album,album_sort,genre,comment,grouping,composer,conductor,release_type,is_compilation,year,track_number,disc_number,duration_ms,bitrate,sample_rate,bits_per_sample,channels,codec,replaygain_track,replaygain_album,replay_peak,rating,loved,play_count,last_played_at,file_modified_at,file_size,artwork_path,lyrics,lyrics_source,chapters_json,is_missing,added_at,updated_at)
        VALUES($path,$media_path,$cue_sheet_path,$segment_start_ms,$segment_end_ms,$title,$artist,$artist_sort,$album_artist,$album_artist_sort,$album,$album_sort,$genre,$comment,$grouping,$composer,$conductor,$release_type,$is_compilation,$year,$track_number,$disc_number,$duration_ms,$bitrate,$sample_rate,$bits_per_sample,$channels,$codec,$replaygain_track,$replaygain_album,$replay_peak,$rating,$loved,$play_count,$last_played_at,$file_modified_at,$file_size,$artwork_path,CASE WHEN $lyrics_loaded = 1 THEN $lyrics ELSE '' END,CASE WHEN $lyrics_loaded = 1 THEN $lyrics_source ELSE 'none' END,$chapters_json,0,$now,$now)
        ON CONFLICT(path) DO UPDATE SET media_path=excluded.media_path,cue_sheet_path=excluded.cue_sheet_path,segment_start_ms=excluded.segment_start_ms,segment_end_ms=excluded.segment_end_ms,title=excluded.title,artist=excluded.artist,artist_sort=excluded.artist_sort,album_artist=excluded.album_artist,album_artist_sort=excluded.album_artist_sort,album=excluded.album,album_sort=excluded.album_sort,genre=excluded.genre,comment=excluded.comment,grouping=excluded.grouping,composer=excluded.composer,conductor=excluded.conductor,release_type=excluded.release_type,is_compilation=excluded.is_compilation,year=excluded.year,track_number=excluded.track_number,disc_number=excluded.disc_number,duration_ms=excluded.duration_ms,bitrate=excluded.bitrate,sample_rate=excluded.sample_rate,bits_per_sample=excluded.bits_per_sample,channels=excluded.channels,codec=excluded.codec,replaygain_track=excluded.replaygain_track,replaygain_album=excluded.replaygain_album,replay_peak=excluded.replay_peak,file_modified_at=excluded.file_modified_at,file_size=excluded.file_size,artwork_path=excluded.artwork_path,lyrics=CASE WHEN $lyrics_loaded = 1 THEN excluded.lyrics ELSE tracks.lyrics END,lyrics_source=CASE WHEN $lyrics_loaded = 1 THEN excluded.lyrics_source ELSE tracks.lyrics_source END,chapters_json=excluded.chapters_json,is_missing=0,updated_at=excluded.updated_at;
        """;
}
