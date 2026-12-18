using System.Globalization;
using Microsoft.Data.Sqlite;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Models;

namespace RemoteDesk.Data.Repositories;

public sealed class SqliteConnectionHistoryRepository : IConnectionHistoryRepository
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly IDatabaseInitializer _initializer;

    public SqliteConnectionHistoryRepository(
        SqliteConnectionFactory connectionFactory,
        IDatabaseInitializer initializer)
    {
        _connectionFactory = connectionFactory;
        _initializer = initializer;
    }

    public async Task<IReadOnlyList<ConnectionRecord>> GetRecentAsync(int limit = 100, CancellationToken cancellationToken = default)
    {
        await _initializer.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, RemoteDeviceName, RemoteIpAddress, LocalUser, Direction, StartedAtUtc, EndedAtUtc, Status, Notes
            FROM ConnectionHistory
            ORDER BY StartedAtUtc DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 1000));

        var items = new List<ConnectionRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            items.Add(MapRecord(reader));
        }

        return items;
    }

    public async Task AddAsync(ConnectionRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await _initializer.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO ConnectionHistory (Id, RemoteDeviceName, RemoteIpAddress, LocalUser, Direction, StartedAtUtc, EndedAtUtc, Status, Notes)
            VALUES ($id, $name, $ip, $user, $dir, $started, $ended, $status, $notes);
            """;
        command.Parameters.AddWithValue("$id", string.IsNullOrWhiteSpace(record.Id) ? Guid.NewGuid().ToString("N") : record.Id);
        command.Parameters.AddWithValue("$name", record.RemoteDeviceName);
        command.Parameters.AddWithValue("$ip", record.RemoteIpAddress);
        command.Parameters.AddWithValue("$user", record.LocalUser);
        command.Parameters.AddWithValue("$dir", (int)record.Direction);
        command.Parameters.AddWithValue("$started", record.StartedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$ended", record.EndedAtUtc.HasValue ? record.EndedAtUtc.Value.ToString("O", CultureInfo.InvariantCulture) : DBNull.Value);
        command.Parameters.AddWithValue("$status", (int)record.Status);
        command.Parameters.AddWithValue("$notes", record.Notes ?? string.Empty);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateEndAsync(
        string recordId,
        DateTimeOffset endedAtUtc,
        SessionEndStatus status,
        string? notes = null,
        CancellationToken cancellationToken = default)
    {
        await _initializer.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE ConnectionHistory
            SET EndedAtUtc = $ended,
                Status = $status,
                Notes = COALESCE($notes, Notes)
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$ended", endedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$status", (int)status);
        command.Parameters.AddWithValue("$notes", notes is null ? DBNull.Value : notes);
        command.Parameters.AddWithValue("$id", recordId);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        await _initializer.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM ConnectionHistory;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static ConnectionRecord MapRecord(SqliteDataReader reader)
    {
        var started = DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        DateTimeOffset? ended = reader.IsDBNull(6)
            ? null
            : DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

        return new ConnectionRecord
        {
            Id = reader.GetString(0),
            RemoteDeviceName = reader.GetString(1),
            RemoteIpAddress = reader.GetString(2),
            LocalUser = reader.GetString(3),
            Direction = (SessionDirection)reader.GetInt32(4),
            StartedAtUtc = started,
            EndedAtUtc = ended,
            Status = (SessionEndStatus)reader.GetInt32(7),
            Notes = reader.GetString(8)
        };
    }
}
