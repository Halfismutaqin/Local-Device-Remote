using System.Globalization;
using Microsoft.Data.Sqlite;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Models;

namespace RemoteDesk.Data.Repositories;

public sealed class SqliteActivityLogRepository : IActivityLogRepository
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly IDatabaseInitializer _initializer;

    public SqliteActivityLogRepository(
        SqliteConnectionFactory connectionFactory,
        IDatabaseInitializer initializer)
    {
        _connectionFactory = connectionFactory;
        _initializer = initializer;
    }

    public async Task AddAsync(ActivityLogEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await _initializer.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO ActivityLogs (Id, TimestampUtc, Category, Severity, Actor, RemoteIpAddress, Summary, Details)
            VALUES ($id, $ts, $cat, $sev, $actor, $ip, $summary, $details);
            """;

        command.Parameters.AddWithValue("$id", string.IsNullOrWhiteSpace(entry.Id) ? Guid.NewGuid().ToString("N") : entry.Id);
        command.Parameters.AddWithValue("$ts", entry.TimestampUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$cat", (int)entry.Category);
        command.Parameters.AddWithValue("$sev", (int)entry.Severity);
        command.Parameters.AddWithValue("$actor", entry.Actor ?? Environment.UserName);
        command.Parameters.AddWithValue("$ip", entry.RemoteIpAddress ?? string.Empty);
        command.Parameters.AddWithValue("$summary", entry.Summary ?? string.Empty);
        command.Parameters.AddWithValue("$details", entry.Details ?? string.Empty);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ActivityLogEntry>> GetRecentAsync(
        int limit = 200,
        ActivityCategory? category = null,
        CancellationToken cancellationToken = default)
    {
        await _initializer.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        if (category.HasValue)
        {
            command.CommandText = """
                SELECT Id, TimestampUtc, Category, Severity, Actor, RemoteIpAddress, Summary, Details
                FROM ActivityLogs
                WHERE Category = $cat
                ORDER BY TimestampUtc DESC
                LIMIT $limit;
                """;
            command.Parameters.AddWithValue("$cat", (int)category.Value);
        }
        else
        {
            command.CommandText = """
                SELECT Id, TimestampUtc, Category, Severity, Actor, RemoteIpAddress, Summary, Details
                FROM ActivityLogs
                ORDER BY TimestampUtc DESC
                LIMIT $limit;
                """;
        }

        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 1000));

        var items = new List<ActivityLogEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            items.Add(MapEntry(reader));
        }

        return items;
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        await _initializer.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM ActivityLogs;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static ActivityLogEntry MapEntry(SqliteDataReader reader)
    {
        var ts = DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        return new ActivityLogEntry
        {
            Id = reader.GetString(0),
            TimestampUtc = ts,
            Category = (ActivityCategory)reader.GetInt32(2),
            Severity = (ActivitySeverity)reader.GetInt32(3),
            Actor = reader.GetString(4),
            RemoteIpAddress = reader.GetString(5),
            Summary = reader.GetString(6),
            Details = reader.GetString(7)
        };
    }
}
