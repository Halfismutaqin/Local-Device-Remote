using Microsoft.Extensions.Logging;

namespace RemoteDesk.Data;

public interface IDatabaseInitializer
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
}

public sealed class SqliteDatabaseInitializer : IDatabaseInitializer
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly ILogger<SqliteDatabaseInitializer> _logger;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;

    public SqliteDatabaseInitializer(
        SqliteConnectionFactory connectionFactory,
        ILogger<SqliteDatabaseInitializer> logger)
    {
        _connectionFactory = connectionFactory;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized)
        {
            return;
        }

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            await using var connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA foreign_keys = ON;

                CREATE TABLE IF NOT EXISTS Devices (
                    Id TEXT PRIMARY KEY NOT NULL,
                    DeviceName TEXT NOT NULL,
                    IpAddress TEXT NOT NULL UNIQUE,
                    Port INTEGER NOT NULL DEFAULT 49153,
                    OsVersion TEXT NOT NULL DEFAULT 'Windows',
                    Status INTEGER NOT NULL DEFAULT 0,
                    IsFavorite INTEGER NOT NULL DEFAULT 0,
                    IsManuallyAdded INTEGER NOT NULL DEFAULT 0,
                    LastSeenUtc TEXT NOT NULL,
                    LatencyMs INTEGER NULL,
                    CertFingerprint TEXT NOT NULL DEFAULT ''
                );

                CREATE INDEX IF NOT EXISTS IX_Devices_IpAddress ON Devices(IpAddress);
                CREATE INDEX IF NOT EXISTS IX_Devices_IsFavorite ON Devices(IsFavorite);

                CREATE TABLE IF NOT EXISTS ConnectionHistory (
                    Id TEXT PRIMARY KEY NOT NULL,
                    RemoteDeviceName TEXT NOT NULL,
                    RemoteIpAddress TEXT NOT NULL,
                    LocalUser TEXT NOT NULL,
                    Direction INTEGER NOT NULL,
                    StartedAtUtc TEXT NOT NULL,
                    EndedAtUtc TEXT NULL,
                    Status INTEGER NOT NULL,
                    Notes TEXT NOT NULL DEFAULT ''
                );

                CREATE INDEX IF NOT EXISTS IX_ConnectionHistory_StartedAtUtc ON ConnectionHistory(StartedAtUtc DESC);

                CREATE TABLE IF NOT EXISTS AppSettings (
                    Key TEXT PRIMARY KEY NOT NULL,
                    Value TEXT NOT NULL,
                    UpdatedAtUtc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS ActivityLogs (
                    Id TEXT PRIMARY KEY NOT NULL,
                    TimestampUtc TEXT NOT NULL,
                    Category INTEGER NOT NULL,
                    Severity INTEGER NOT NULL,
                    Actor TEXT NOT NULL,
                    RemoteIpAddress TEXT NOT NULL DEFAULT '',
                    Summary TEXT NOT NULL,
                    Details TEXT NOT NULL DEFAULT ''
                );

                CREATE INDEX IF NOT EXISTS IX_ActivityLogs_TimestampUtc ON ActivityLogs(TimestampUtc DESC);
                """;

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            // Safe schema migration for existing Stage 1-5 databases
            await EnsureColumnExistsAsync(connection, "Devices", "CertFingerprint", "TEXT NOT NULL DEFAULT ''", cancellationToken).ConfigureAwait(false);

            _initialized = true;
            _logger.LogInformation("SQLite database initialized at {DatabasePath}", _connectionFactory.DatabasePath);
        }
        finally
        {
            _initLock.Release();
        }
    }

    private static async Task EnsureColumnExistsAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        string tableName,
        string columnName,
        string columnDefinition,
        CancellationToken cancellationToken)
    {
        await using var checkCmd = connection.CreateCommand();
        checkCmd.CommandText = $"PRAGMA table_info({tableName});";
        await using var reader = await checkCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        await using var alterCmd = connection.CreateCommand();
        alterCmd.CommandText = $"ALTER TABLE {tableName} ADD COLUMN {columnName} {columnDefinition};";
        await alterCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
