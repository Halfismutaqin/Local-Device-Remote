using System.Globalization;
using Microsoft.Data.Sqlite;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Models;

namespace RemoteDesk.Data.Repositories;

public sealed class SqliteDeviceRepository : IDeviceRepository
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly IDatabaseInitializer _initializer;

    public SqliteDeviceRepository(
        SqliteConnectionFactory connectionFactory,
        IDatabaseInitializer initializer)
    {
        _connectionFactory = connectionFactory;
        _initializer = initializer;
    }

    public async Task<IReadOnlyList<DeviceInfo>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await _initializer.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, DeviceName, IpAddress, Port, OsVersion, Status, IsFavorite, IsManuallyAdded, LastSeenUtc, LatencyMs, CertFingerprint
            FROM Devices
            ORDER BY IsFavorite DESC, Status DESC, DeviceName ASC;
            """;

        var result = new List<DeviceInfo>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(MapDevice(reader));
        }

        return result;
    }

    public async Task<DeviceInfo?> GetByIpAsync(string ipAddress, CancellationToken cancellationToken = default)
    {
        await _initializer.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, DeviceName, IpAddress, Port, OsVersion, Status, IsFavorite, IsManuallyAdded, LastSeenUtc, LatencyMs, CertFingerprint
            FROM Devices
            WHERE IpAddress = $ip
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$ip", ipAddress.Trim());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return MapDevice(reader);
        }

        return null;
    }

    public async Task UpsertAsync(DeviceInfo device, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        await _initializer.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Devices (Id, DeviceName, IpAddress, Port, OsVersion, Status, IsFavorite, IsManuallyAdded, LastSeenUtc, LatencyMs, CertFingerprint)
            VALUES ($id, $name, $ip, $port, $os, $status, $fav, $manual, $lastSeen, $latency, $fp)
            ON CONFLICT(IpAddress) DO UPDATE SET
                DeviceName = excluded.DeviceName,
                Port = excluded.Port,
                OsVersion = excluded.OsVersion,
                Status = excluded.Status,
                IsFavorite = CASE WHEN Devices.IsFavorite = 1 THEN 1 ELSE excluded.IsFavorite END,
                IsManuallyAdded = CASE WHEN Devices.IsManuallyAdded = 1 THEN 1 ELSE excluded.IsManuallyAdded END,
                LastSeenUtc = excluded.LastSeenUtc,
                LatencyMs = excluded.LatencyMs,
                CertFingerprint = CASE WHEN excluded.CertFingerprint <> '' THEN excluded.CertFingerprint ELSE Devices.CertFingerprint END;
            """;

        command.Parameters.AddWithValue("$id", string.IsNullOrWhiteSpace(device.Id) ? Guid.NewGuid().ToString("N") : device.Id);
        command.Parameters.AddWithValue("$name", device.DeviceName.Trim());
        command.Parameters.AddWithValue("$ip", device.IpAddress.Trim());
        command.Parameters.AddWithValue("$port", device.Port);
        command.Parameters.AddWithValue("$os", string.IsNullOrWhiteSpace(device.OsVersion) ? "Windows" : device.OsVersion.Trim());
        command.Parameters.AddWithValue("$status", (int)device.Status);
        command.Parameters.AddWithValue("$fav", device.IsFavorite ? 1 : 0);
        command.Parameters.AddWithValue("$manual", device.IsManuallyAdded ? 1 : 0);
        command.Parameters.AddWithValue("$lastSeen", device.LastSeenUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$latency", device.LatencyMs.HasValue ? device.LatencyMs.Value : DBNull.Value);
        command.Parameters.AddWithValue("$fp", device.CertFingerprint ?? string.Empty);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetStatusByIpAsync(
        string ipAddress,
        DeviceStatus status,
        int? latencyMs = null,
        DateTimeOffset? lastSeenUtc = null,
        CancellationToken cancellationToken = default)
    {
        await _initializer.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE Devices
            SET Status = $status,
                LatencyMs = $latency,
                LastSeenUtc = COALESCE($lastSeen, LastSeenUtc)
            WHERE IpAddress = $ip;
            """;
        command.Parameters.AddWithValue("$status", (int)status);
        command.Parameters.AddWithValue("$latency", latencyMs.HasValue ? latencyMs.Value : DBNull.Value);
        command.Parameters.AddWithValue("$lastSeen", lastSeenUtc.HasValue ? lastSeenUtc.Value.ToString("O", CultureInfo.InvariantCulture) : DBNull.Value);
        command.Parameters.AddWithValue("$ip", ipAddress.Trim());

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task MarkAllOfflineAsync(CancellationToken cancellationToken = default)
    {
        await _initializer.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Devices SET Status = $offline, LatencyMs = NULL;";
        command.Parameters.AddWithValue("$offline", (int)DeviceStatus.Offline);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetFavoriteAsync(string deviceId, bool isFavorite, CancellationToken cancellationToken = default)
    {
        await _initializer.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Devices SET IsFavorite = $fav WHERE Id = $id;";
        command.Parameters.AddWithValue("$fav", isFavorite ? 1 : 0);
        command.Parameters.AddWithValue("$id", deviceId);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        await _initializer.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Devices WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", deviceId);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static DeviceInfo MapDevice(SqliteDataReader reader)
    {
        var lastSeenText = reader.GetString(8);
        var lastSeen = DateTimeOffset.TryParse(lastSeenText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : DateTimeOffset.UtcNow;

        return new DeviceInfo
        {
            Id = reader.GetString(0),
            DeviceName = reader.GetString(1),
            IpAddress = reader.GetString(2),
            Port = reader.GetInt32(3),
            OsVersion = reader.GetString(4),
            Status = (DeviceStatus)reader.GetInt32(5),
            IsFavorite = reader.GetInt32(6) != 0,
            IsManuallyAdded = reader.GetInt32(7) != 0,
            LastSeenUtc = lastSeen,
            LatencyMs = reader.IsDBNull(9) ? null : reader.GetInt32(9),
            CertFingerprint = reader.IsDBNull(10) ? string.Empty : reader.GetString(10)
        };
    }
}
