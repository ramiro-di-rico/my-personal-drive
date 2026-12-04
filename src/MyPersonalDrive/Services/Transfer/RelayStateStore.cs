using System.Globalization;
using Microsoft.Data.Sqlite;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Providers;

namespace MyPersonalDrive.Services.Transfer;

/// <summary>
/// Persistence for drive-to-drive pairs and their per-side baseline (docs/archive/PLAN-CLOUD-TRANSFER.md
/// §4.2), in <c>cache.db</c>'s <c>RelayPairs</c>/<c>RelayState</c> tables (migration 11). One store
/// for every account, unlike the per-account stores: a pair belongs to two. Same rules as
/// <see cref="StorageUsageStore"/>: the shared migration list, work off the caller's thread via
/// <see cref="SqliteOffThread"/>, parameterized commands.
/// </summary>
public sealed class RelayStateStore
{
    private readonly string _connectionString;

    public RelayStateStore(string dbPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        _connectionString = SqliteOffThread.ConnectionStringFor(dbPath);

        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        SqliteMigrationRunner.Apply(connection, DriveDatabaseMigrations.All);
    }

    /// <summary>The account key the per-account stores use for a provider's one session (see <c>App.BuildAccountContext</c>).</summary>
    public static string AccountKeyFor(ProviderId provider) => $"{provider.ToString().ToLowerInvariant()}:default";

    /// <summary>Adds a pair and returns it with its new id. Throws <see cref="SqliteException"/> on a duplicate.</summary>
    public Task<RelayPair> AddPairAsync(RelayPair pair, CancellationToken cancellationToken = default)
        => SqliteOffThread.RunAsync(async () =>
        {
            using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO RelayPairs (SourceAccountKey, SourcePath, DestinationAccountKey, DestinationPath, MirrorDeletes, IsEnabled, IsPaused)
                VALUES (@SourceAccountKey, @SourcePath, @DestinationAccountKey, @DestinationPath, @MirrorDeletes, @IsEnabled, @IsPaused);
                SELECT last_insert_rowid();
                """;
            command.Parameters.AddWithValue("@SourceAccountKey", AccountKeyFor(pair.Source));
            command.Parameters.AddWithValue("@SourcePath", pair.SourcePath);
            command.Parameters.AddWithValue("@DestinationAccountKey", AccountKeyFor(pair.Destination));
            command.Parameters.AddWithValue("@DestinationPath", pair.DestinationPath);
            command.Parameters.AddWithValue("@MirrorDeletes", pair.MirrorDeletes ? 1 : 0);
            command.Parameters.AddWithValue("@IsEnabled", pair.IsEnabled ? 1 : 0);
            command.Parameters.AddWithValue("@IsPaused", pair.IsPaused ? 1 : 0);
            var id = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
            return pair with { Id = id };
        }, cancellationToken);

    /// <summary>Every pair, oldest first. A row naming a provider this build doesn't know is skipped, not thrown on.</summary>
    public Task<IReadOnlyList<RelayPair>> GetPairsAsync(CancellationToken cancellationToken = default)
        => SqliteOffThread.RunAsync<IReadOnlyList<RelayPair>>(async () =>
        {
            using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            var command = connection.CreateCommand();
            command.CommandText = """
                SELECT Id, SourceAccountKey, SourcePath, DestinationAccountKey, DestinationPath,
                       MirrorDeletes, IsEnabled, IsPaused, LastRunAt, LastStatus, LastError
                FROM RelayPairs ORDER BY Id
                """;
            var pairs = new List<RelayPair>();
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (ProviderOf(reader.GetString(1)) is not { } source || ProviderOf(reader.GetString(3)) is not { } destination)
                {
                    continue;
                }

                pairs.Add(new RelayPair(
                    Id: reader.GetInt32(0),
                    Source: source,
                    SourcePath: reader.GetString(2),
                    Destination: destination,
                    DestinationPath: reader.GetString(4),
                    MirrorDeletes: reader.GetInt32(5) != 0,
                    IsEnabled: reader.GetInt32(6) != 0,
                    IsPaused: reader.GetInt32(7) != 0,
                    LastRunAt: reader.IsDBNull(8) ? null : ParseTimestamp(reader.GetString(8)),
                    LastStatus: Enum.TryParse<SyncPairStatus>(reader.GetString(9), out var status) ? status : SyncPairStatus.Never,
                    LastError: reader.IsDBNull(10) ? null : reader.GetString(10)));
            }

            return pairs;
        }, cancellationToken);

    public Task UpdateRunResultAsync(int pairId, DateTimeOffset at, SyncPairStatus status, string? error, CancellationToken cancellationToken = default)
        => ExecuteAsync(
            "UPDATE RelayPairs SET LastRunAt = @At, LastStatus = @Status, LastError = @Error WHERE Id = @Id",
            command =>
            {
                command.Parameters.AddWithValue("@At", FormatTimestamp(at));
                command.Parameters.AddWithValue("@Status", status.ToString());
                command.Parameters.AddWithValue("@Error", (object?)error ?? DBNull.Value);
                command.Parameters.AddWithValue("@Id", pairId);
            },
            cancellationToken);

    public Task SetPausedAsync(int pairId, bool paused, CancellationToken cancellationToken = default)
        => ExecuteAsync(
            "UPDATE RelayPairs SET IsPaused = @Paused WHERE Id = @Id",
            command =>
            {
                command.Parameters.AddWithValue("@Paused", paused ? 1 : 0);
                command.Parameters.AddWithValue("@Id", pairId);
            },
            cancellationToken);

    /// <summary>Removes the pair and its baseline. The files it copied stay where they are.</summary>
    public Task RemovePairAsync(int pairId, CancellationToken cancellationToken = default)
        => ExecuteAsync(
            "DELETE FROM RelayState WHERE PairId = @Id; DELETE FROM RelayPairs WHERE Id = @Id;",
            command => command.Parameters.AddWithValue("@Id", pairId),
            cancellationToken);

    public Task<IReadOnlyDictionary<string, RelayBaselineEntry>> LoadBaselineAsync(int pairId, CancellationToken cancellationToken = default)
        => SqliteOffThread.RunAsync<IReadOnlyDictionary<string, RelayBaselineEntry>>(async () =>
        {
            using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            var command = connection.CreateCommand();
            command.CommandText = """
                SELECT RelativePath, IsFolder,
                       SourceNodeId, SourceSize, SourceModifiedAt, SourceHash, SourceHashAlgorithm,
                       DestinationNodeId, DestinationSize, DestinationModifiedAt, DestinationHash, DestinationHashAlgorithm
                FROM RelayState WHERE PairId = @PairId
                """;
            command.Parameters.AddWithValue("@PairId", pairId);
            var baseline = new Dictionary<string, RelayBaselineEntry>(StringComparer.Ordinal);
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var path = reader.GetString(0);
                var isFolder = reader.GetInt32(1) != 0;
                baseline[path] = new RelayBaselineEntry(path, isFolder, ReadFingerprint(reader, 2, path, isFolder), ReadFingerprint(reader, 7, path, isFolder));
            }

            return baseline;
        }, cancellationToken);

    /// <summary>Writes (or replaces) the baseline rows for these paths, in one transaction.</summary>
    public Task RecordAsync(int pairId, IReadOnlyCollection<RelayBaselineEntry> entries, CancellationToken cancellationToken = default)
        => SqliteOffThread.RunAsync(async () =>
        {
            if (entries.Count == 0)
            {
                return;
            }

            using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            using var transaction = connection.BeginTransaction();
            foreach (var entry in entries)
            {
                var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT OR REPLACE INTO RelayState (
                        PairId, RelativePath, IsFolder,
                        SourceNodeId, SourceSize, SourceModifiedAt, SourceHash, SourceHashAlgorithm,
                        DestinationNodeId, DestinationSize, DestinationModifiedAt, DestinationHash, DestinationHashAlgorithm)
                    VALUES (
                        @PairId, @RelativePath, @IsFolder,
                        @SourceNodeId, @SourceSize, @SourceModifiedAt, @SourceHash, @SourceHashAlgorithm,
                        @DestinationNodeId, @DestinationSize, @DestinationModifiedAt, @DestinationHash, @DestinationHashAlgorithm)
                    """;
                command.Parameters.AddWithValue("@PairId", pairId);
                command.Parameters.AddWithValue("@RelativePath", entry.RelativePath);
                command.Parameters.AddWithValue("@IsFolder", entry.IsFolder ? 1 : 0);
                AddFingerprint(command, "Source", entry.SourceAtRelay);
                AddFingerprint(command, "Destination", entry.DestinationAtRelay);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }, cancellationToken);

    public Task ClearBaselineAsync(int pairId, IReadOnlyCollection<string> relativePaths, CancellationToken cancellationToken = default)
        => SqliteOffThread.RunAsync(async () =>
        {
            if (relativePaths.Count == 0)
            {
                return;
            }

            using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            using var transaction = connection.BeginTransaction();
            foreach (var path in relativePaths)
            {
                var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "DELETE FROM RelayState WHERE PairId = @PairId AND RelativePath = @RelativePath";
                command.Parameters.AddWithValue("@PairId", pairId);
                command.Parameters.AddWithValue("@RelativePath", path);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }, cancellationToken);

    private Task ExecuteAsync(string sql, Action<SqliteCommand> bind, CancellationToken cancellationToken)
        => SqliteOffThread.RunAsync(async () =>
        {
            using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            var command = connection.CreateCommand();
            command.CommandText = sql;
            bind(command);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }, cancellationToken);

    private static ProviderId? ProviderOf(string accountKey)
        => Enum.TryParse<ProviderId>(accountKey.Split(':')[0], ignoreCase: true, out var provider) ? provider : null;

    private static void AddFingerprint(SqliteCommand command, string side, NodeFingerprint? fingerprint)
    {
        command.Parameters.AddWithValue($"@{side}NodeId", (object?)fingerprint?.NodeId ?? DBNull.Value);
        command.Parameters.AddWithValue($"@{side}Size", (object?)fingerprint?.Size ?? DBNull.Value);
        command.Parameters.AddWithValue($"@{side}ModifiedAt", fingerprint?.ModifiedAt is { } at ? FormatTimestamp(at) : DBNull.Value);
        command.Parameters.AddWithValue($"@{side}Hash", (object?)fingerprint?.ContentHash ?? DBNull.Value);
        command.Parameters.AddWithValue($"@{side}HashAlgorithm", (object?)fingerprint?.HashAlgorithm?.ToString() ?? DBNull.Value);
    }

    /// <summary>A side with none of its columns set reads back as null: nothing was recorded for it.</summary>
    private static NodeFingerprint? ReadFingerprint(SqliteDataReader reader, int first, string path, bool isFolder)
    {
        if (Enumerable.Range(first, 5).All(reader.IsDBNull))
        {
            return null;
        }

        return new NodeFingerprint(
            path,
            isFolder,
            reader.IsDBNull(first + 1) ? null : reader.GetInt64(first + 1),
            reader.IsDBNull(first + 2) ? null : ParseTimestamp(reader.GetString(first + 2)),
            reader.IsDBNull(first) ? null : reader.GetString(first),
            reader.IsDBNull(first + 3) ? null : reader.GetString(first + 3),
            !reader.IsDBNull(first + 4) && Enum.TryParse<RemoteHashAlgorithm>(reader.GetString(first + 4), out var algorithm) ? algorithm : null);
    }

    private static string FormatTimestamp(DateTimeOffset timestamp) => timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset? ParseTimestamp(string text)
        => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed) ? parsed : null;
}
