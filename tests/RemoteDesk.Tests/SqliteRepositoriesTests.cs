using System.IO;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteDesk.Core.Models;
using RemoteDesk.Data;
using RemoteDesk.Data.Repositories;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class SqliteRepositoriesTests : IDisposable
{
    private readonly string _tempDbPath;
    private readonly SqliteConnectionFactory _factory;
    private readonly SqliteDatabaseInitializer _initializer;

    public SqliteRepositoriesTests()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), $"remotedesk_test_{Guid.NewGuid():N}.db");
        _factory = new SqliteConnectionFactory(_tempDbPath);
        _initializer = new SqliteDatabaseInitializer(_factory, NullLogger<SqliteDatabaseInitializer>.Instance);
    }

    [Fact]
    public async Task DeviceRepository_CrudAndFavorites_PersistsToSqlite()
    {
        var repo = new SqliteDeviceRepository(_factory, _initializer);

        var pc = new DeviceInfo
        {
            DeviceName = "PC-FINANCE-01",
            IpAddress = "192.168.1.25",
            Port = 49153,
            OsVersion = "Windows 11 Pro",
            Status = DeviceStatus.Online,
            IsManuallyAdded = true,
            LatencyMs = 2
        };

        await repo.UpsertAsync(pc);

        var loaded = await repo.GetByIpAsync("192.168.1.25");
        Assert.NotNull(loaded);
        Assert.Equal("PC-FINANCE-01", loaded!.DeviceName);
        Assert.False(loaded.IsFavorite);

        await repo.SetFavoriteAsync(loaded.Id, true);
        var updated = await repo.GetByIpAsync("192.168.1.25");
        Assert.NotNull(updated);
        Assert.True(updated!.IsFavorite);

        await repo.DeleteAsync(loaded.Id);
        var deleted = await repo.GetByIpAsync("192.168.1.25");
        Assert.Null(deleted);
    }

    [Fact]
    public async Task ConnectionHistoryRepository_AddAndUpdateEnd_PersistsDuration()
    {
        var repo = new SqliteConnectionHistoryRepository(_factory, _initializer);
        var start = DateTimeOffset.UtcNow.AddMinutes(-5);
        var record = new ConnectionRecord
        {
            RemoteDeviceName = "PC-IT-02",
            RemoteIpAddress = "192.168.1.12",
            LocalUser = "admin",
            Direction = SessionDirection.OutgoingViewer,
            StartedAtUtc = start,
            Status = SessionEndStatus.Active
        };

        await repo.AddAsync(record);
        await repo.UpdateEndAsync(record.Id, start.AddMinutes(3), SessionEndStatus.Completed, "Normal disconnect");

        var items = await repo.GetRecentAsync(10);
        Assert.Single(items);
        Assert.Equal(SessionEndStatus.Completed, items[0].Status);
        Assert.Equal(TimeSpan.FromMinutes(3), items[0].Duration);
    }

    [Fact]
    public async Task SettingsRepository_SetAndGet_PersistsValues()
    {
        var repo = new SqliteSettingsRepository(_factory, _initializer);

        await repo.SetAsync("TcpControlPort", "49200");
        await repo.SetAsync("DeviceName", "WORKSTATION-A");

        Assert.Equal("49200", await repo.GetAsync("TcpControlPort"));
        Assert.Equal("WORKSTATION-A", await repo.GetAsync("DeviceName"));

        var all = await repo.GetAllAsync();
        Assert.Equal(2, all.Count);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_tempDbPath))
        {
            File.Delete(_tempDbPath);
        }
    }
}
