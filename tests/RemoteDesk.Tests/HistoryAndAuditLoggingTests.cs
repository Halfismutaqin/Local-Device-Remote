using System.IO;
using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteDesk.App.ViewModels;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Configuration;
using RemoteDesk.Core.Export;
using RemoteDesk.Core.Models;
using RemoteDesk.Data;
using RemoteDesk.Data.Repositories;
using RemoteDesk.Host;
using RemoteDesk.Host.Capture;
using RemoteDesk.Host.Input;
using RemoteDesk.Viewer;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class HistoryAndAuditLoggingTests : IDisposable
{
    private readonly List<string> _tempFiles = new();
    private readonly List<string> _tempDirs = new();

    [Fact]
    public void ConnectionHistoryCsvExporter_EscapesCommasQuotesAndNeutralizesFormulaInjection()
    {
        var start = new DateTimeOffset(2026, 12, 11, 8, 0, 0, TimeSpan.Zero);
        var records = new[]
        {
            new ConnectionRecord
            {
                Id = "rec1",
                RemoteDeviceName = "PC, \"Finance\"",
                RemoteIpAddress = "192.168.1.50",
                LocalUser = "admin",
                Direction = SessionDirection.OutgoingViewer,
                StartedAtUtc = start,
                EndedAtUtc = start.AddSeconds(125),
                Status = SessionEndStatus.Completed,
                Notes = "=SUM(A1:A2)"
            }
        };

        var csv = ConnectionHistoryCsvExporter.ExportToCsv(records);

        Assert.Contains("Id,DeviceName,IpAddress,LocalUser,Direction", csv);
        Assert.Contains("\"PC, \"\"Finance\"\"\"", csv);
        Assert.Contains(",125,Completed,'=SUM(A1:A2)", csv);
    }

    [Fact]
    public async Task SqliteActivityLogRepository_PersistsFiltersByCategoryAndClears()
    {
        var (_, _, activityRepo) = CreateTempRepositories();

        await activityRepo.AddAsync(new ActivityLogEntry
        {
            Category = ActivityCategory.Security,
            Severity = ActivitySeverity.Warning,
            Actor = "viewer1",
            RemoteIpAddress = "192.168.1.40",
            Summary = "Password salah",
            Details = "Attempt 1"
        });

        await activityRepo.AddAsync(new ActivityLogEntry
        {
            Category = ActivityCategory.Session,
            Severity = ActivitySeverity.Info,
            Actor = "admin",
            RemoteIpAddress = "192.168.1.41",
            Summary = "Sesi diterima",
            Details = "TLS 1.3"
        });

        var all = await activityRepo.GetRecentAsync(50);
        Assert.Equal(2, all.Count);

        var securityOnly = await activityRepo.GetRecentAsync(50, ActivityCategory.Security);
        Assert.Single(securityOnly);
        Assert.Equal("Password salah", securityOnly[0].Summary);

        await activityRepo.ClearAsync();
        Assert.Empty(await activityRepo.GetRecentAsync(50));
    }

    [Fact]
    public async Task ConnectionHistoryViewModel_ComputesStatsAndAppliesFilters()
    {
        var (_, historyRepo, activityRepo) = CreateTempRepositories();
        var now = DateTimeOffset.UtcNow;

        await historyRepo.AddAsync(new ConnectionRecord
        {
            RemoteDeviceName = "PC-FINANCE",
            RemoteIpAddress = "192.168.1.20",
            LocalUser = "budi",
            Direction = SessionDirection.OutgoingViewer,
            StartedAtUtc = now.AddMinutes(-10),
            EndedAtUtc = now.AddMinutes(-5), // 5 min = 300s
            Status = SessionEndStatus.Completed,
            Notes = "TLS 1.3"
        });

        await historyRepo.AddAsync(new ConnectionRecord
        {
            RemoteDeviceName = "PC-HRD",
            RemoteIpAddress = "192.168.1.30",
            LocalUser = "siti",
            Direction = SessionDirection.IncomingHost,
            StartedAtUtc = now.AddMinutes(-3),
            EndedAtUtc = now.AddMinutes(-3),
            Status = SessionEndStatus.Rejected,
            Notes = "Ditolak"
        });

        var vm = new ConnectionHistoryViewModel(historyRepo, activityRepo, new RemoteDeskOptions());
        await vm.LoadAsync();

        Assert.Equal(2, vm.TotalSessionsCount);
        Assert.Equal(1, vm.CompletedSessionsCount);
        Assert.Equal(1, vm.RejectedOrFailedCount);
        Assert.Equal("00:05:00", vm.TotalDurationDisplay);
        Assert.Equal(2, vm.Records.Count);

        vm.SelectedDirectionFilter = "Incoming (Host)";
        Assert.Single(vm.Records);
        Assert.Equal("PC-HRD", vm.Records[0].RemoteDeviceName);

        vm.SelectedDirectionFilter = "Semua Arah";
        vm.SearchQuery = "192.168.1.20";
        Assert.Single(vm.Records);
        Assert.Equal("PC-FINANCE", vm.Records[0].RemoteDeviceName);
    }

    [Fact]
    public async Task EndToEnd_SessionApprovalAndRejection_WritesAuditLogs()
    {
        var (_, hostHistory, hostActivity) = CreateTempRepositories();
        var (viewerDevices, viewerHistory, viewerActivity) = CreateTempRepositories();
        using var certProvider = TestSecurityFixtures.CreateIsolatedCertificateProvider(_tempDirs);

        bool allow = false;
        var approval = new TestSecurityFixtures.DelegateApprovalService(_ =>
            allow ? new HostApprovalDecision(true) : new HostApprovalDecision(false, "Ditolak operator"));

        var hostOptions = new RemoteDeskOptions { DeviceName = "PC-AUDIT-HOST", TcpControlPort = 0, RequireHostApproval = true };
        var viewerOptions = new RemoteDeskOptions { DeviceName = "PC-AUDIT-VIEWER", AllowLoopbackConnections = true, ConnectTimeout = TimeSpan.FromSeconds(5) };
        var stubNet = new TestNetworkStub();

        await using var host = new HostBackgroundService(
            hostOptions, stubNet, hostHistory, new EmptyCaptureFactory(), new NoOpInputInjector(),
            certProvider, approval, TestSecurityFixtures.AlwaysApproveFileTransfer(),
            NullLogger<HostBackgroundService>.Instance, IPAddress.Loopback,
            activityLogRepository: hostActivity);

        await using var viewer = new ViewerSessionManager(
            viewerOptions, stubNet, viewerDevices, viewerHistory,
            NullLogger<ViewerSessionManager>.Instance, viewerActivity);

        await host.StartHostAsync();

        // 1. Rejected connection writes Security warning log on Host
        var rejected = await viewer.ConnectAsync($"127.0.0.1:{host.ListeningPort}");
        Assert.False(rejected.Succeeded);

        // 2. Approved connection writes Session info log on both Host and Viewer
        allow = true;
        var approved = await viewer.ConnectAsync($"127.0.0.1:{host.ListeningPort}");
        Assert.True(approved.Succeeded, approved.Message);

        IReadOnlyList<ActivityLogEntry> hostLogs = Array.Empty<ActivityLogEntry>();
        for (int i = 0; i < 20; i++)
        {
            hostLogs = await hostActivity.GetRecentAsync(20);
            if (hostLogs.Any(l => l.Category == ActivityCategory.Session && l.Severity == ActivitySeverity.Info))
            {
                break;
            }

            await Task.Delay(50);
        }

        var viewerLogs = await viewerActivity.GetRecentAsync(20);

        Assert.Contains(hostLogs, l => l.Category == ActivityCategory.Security && l.Severity == ActivitySeverity.Warning);
        Assert.Contains(hostLogs, l => l.Category == ActivityCategory.Session && l.Severity == ActivitySeverity.Info);
        Assert.Contains(viewerLogs, l => l.Category == ActivityCategory.Session && l.Severity == ActivitySeverity.Info);

        await viewer.DisconnectAsync(approved.Session!.SessionId);
    }

    private (SqliteDeviceRepository Devices, SqliteConnectionHistoryRepository History, SqliteActivityLogRepository Activity) CreateTempRepositories()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"remotedesk_audit_{Guid.NewGuid():N}.db");
        _tempFiles.Add(dbPath);

        var factory = new SqliteConnectionFactory(dbPath);
        var init = new SqliteDatabaseInitializer(factory, NullLogger<SqliteDatabaseInitializer>.Instance);
        return (
            new SqliteDeviceRepository(factory, init),
            new SqliteConnectionHistoryRepository(factory, init),
            new SqliteActivityLogRepository(factory, init));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in _tempFiles)
        {
            try { if (File.Exists(file)) File.Delete(file); } catch { }
        }

        TestSecurityFixtures.CleanupDirectories(_tempDirs);
    }

    private sealed class EmptyCaptureFactory : IScreenCaptureFactory
    {
        public IReadOnlyList<MonitorDescriptor> GetMonitors() => Array.Empty<MonitorDescriptor>();
        public IScreenCaptureSession CreateCaptureSession(int monitorIndex, int targetFps) => throw new NotSupportedException();
    }

    private sealed class NoOpInputInjector : IInputInjector
    {
        public void Inject(in RemoteInputEvent inputEvent, MonitorInfo? activeMonitor) { }
        public void ReleaseAllHeldInputs() { }
    }

    private sealed class TestNetworkStub : INetworkInterfaceService
    {
        public IReadOnlyList<LanAdapterInfo> GetActiveLanAdapters() =>
        [
            new LanAdapterInfo("Ethernet", "Test LAN", "192.168.1.10", "255.255.255.0", "192.168.1.255", false)
        ];

        public string GetPrimaryLocalIpAddress() => "192.168.1.10";

        public LocalEndpointInfo GetLocalEndpointInfo(string deviceId, int controlPort, int discoveryPort, HostServiceState hostState) =>
            new()
            {
                DeviceId = deviceId,
                MachineName = deviceId,
                PrimaryIpAddress = "192.168.1.10",
                AllLocalIpAddresses = ["192.168.1.10"],
                ControlPort = controlPort,
                DiscoveryPort = discoveryPort,
                HostState = hostState
            };
    }
}
