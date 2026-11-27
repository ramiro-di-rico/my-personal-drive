using System.Globalization;
using Microsoft.Data.Sqlite;
using MyPersonalDrive.Services.Providers;

namespace MyPersonalDrive.Services;

/// <summary>What was last reported for an account, and when — so the caller can decide it is stale.</summary>
public sealed record StoredStorageUsage(StorageUsage Usage, DateTimeOffset FetchedAt);

/// <summary>
/// Persistence for the account's last known storage usage, so the header badge can show it the
/// moment a provider is switched to instead of going blank until the provider answers again.
/// One row per account. Same rules as <see cref="FolderMetricsStore"/>: the shared migration list,
/// work off the caller's thread via <see cref="SqliteOffThread"/>, parameterized commands, and a
/// row that cannot be read degrades to "nothing stored" rather than throwing.
/// </summary>
public sealed class StorageUsageStore
{
    private readonly string _connectionString;
    private readonly string _accountKey;

    /// <param name="accountKey">See <see cref="DriveCacheService"/>'s constructor doc — same account-scoping.</param>
    public StorageUsageStore(string dbPath, string accountKey = "proton:default")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        _connectionString = SqliteOffThread.ConnectionStringFor(dbPath);
        _accountKey = accountKey;

        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        SqliteMigrationRunner.Apply(connection, DriveDatabaseMigrations.All);
    }

    public Task SaveAsync(StorageUsage usage, DateTimeOffset fetchedAt, CancellationToken cancellationToken = default)
        => SqliteOffThread.RunAsync(async () =>
        {
            using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO StorageUsage (AccountKey, UsedBytes, TotalBytes, FetchedAt)
                VALUES (@AccountKey, @UsedBytes, @TotalBytes, @FetchedAt)
                ON CONFLICT(AccountKey) DO UPDATE SET
                    UsedBytes = excluded.UsedBytes,
                    TotalBytes = excluded.TotalBytes,
                    FetchedAt = excluded.FetchedAt;
                """;
            command.Parameters.AddWithValue("@AccountKey", _accountKey);
            command.Parameters.AddWithValue("@UsedBytes", usage.UsedBytes);
            command.Parameters.AddWithValue("@TotalBytes", (object?)usage.TotalBytes ?? DBNull.Value);
            command.Parameters.AddWithValue("@FetchedAt", fetchedAt.ToString("O", CultureInfo.InvariantCulture));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }, cancellationToken);

    public Task<StoredStorageUsage?> GetAsync(CancellationToken cancellationToken = default)
        => SqliteOffThread.RunAsync<StoredStorageUsage?>(async () =>
        {
            using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            var command = connection.CreateCommand();
            command.CommandText = "SELECT UsedBytes, TotalBytes, FetchedAt FROM StorageUsage WHERE AccountKey = @AccountKey";
            command.Parameters.AddWithValue("@AccountKey", _accountKey);

            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            if (!DateTimeOffset.TryParse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var fetchedAt))
            {
                return null;
            }

            long? total = reader.IsDBNull(1) ? null : reader.GetInt64(1);
            return new StoredStorageUsage(new StorageUsage(reader.GetInt64(0), total), fetchedAt);
        }, cancellationToken);

    /// <summary>Forgets the account's usage — on sign-out, so a different account signing in never sees the previous one's figure.</summary>
    public Task ClearAsync(CancellationToken cancellationToken = default)
        => SqliteOffThread.RunAsync(async () =>
        {
            using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM StorageUsage WHERE AccountKey = @AccountKey";
            command.Parameters.AddWithValue("@AccountKey", _accountKey);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }, cancellationToken);
}
