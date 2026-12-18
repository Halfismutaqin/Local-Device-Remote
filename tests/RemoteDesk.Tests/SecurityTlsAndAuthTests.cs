using System.IO;
using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteDesk.App.ViewModels;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Configuration;
using RemoteDesk.Core.Models;
using RemoteDesk.Data;
using RemoteDesk.Data.Repositories;
using RemoteDesk.Host;
using RemoteDesk.Host.Capture;
using RemoteDesk.Host.Input;
using RemoteDesk.Network.Security;
using RemoteDesk.Viewer;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class SecurityTlsAndAuthTests : IDisposable
{
    private readonly List<string> _tempFiles = new();
    private readonly List<string> _tempDirs = new();

    [Fact]
    public void PasswordHasher_HashAndVerify_UsesRandomSaltAndRejectsWrongPassword()
    {
        var hash1 = PasswordHasher.HashPassword("Enterprise@2026!");
        var hash2 = PasswordHasher.HashPassword("Enterprise@2026!");

        Assert.NotEqual(hash1, hash2); // Random salt ensures unique hashes
        Assert.StartsWith("pbkdf2-sha256$", hash1);
        Assert.True(PasswordHasher.VerifyPassword("Enterprise@2026!", hash1));
        Assert.True(PasswordHasher.VerifyPassword("Enterprise@2026!", hash2));
        Assert.False(PasswordHasher.VerifyPassword("WrongPassword", hash1));
        Assert.False(PasswordHasher.VerifyPassword("", hash1));
        Assert.False(PasswordHasher.VerifyPassword("Enterprise@2026!", "invalid-hash"));
    }

    [Fact]
    public void NodeCertificateProvider_GeneratesAndPersistsSelfSignedCertWithSha256Fingerprint()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"remotedesk_cert_persist_{Guid.NewGuid():N}");
        _tempDirs.Add(dir);
        var opts = new RemoteDeskOptions { DataDirectory = dir, DeviceName = "PC-SEC-01" };

        string fp1;
        using (var provider1 = new NodeCertificateProvider(opts, NullLogger<NodeCertificateProvider>.Instance))
        {
            var cert1 = provider1.GetOrCreateServerCertificate();
            Assert.True(cert1.HasPrivateKey);
            fp1 = provider1.GetFormattedSha256Fingerprint();
            Assert.Equal(32 * 3 - 1, fp1.Length); // 32 bytes hex separated by colons
        }

        using var provider2 = new NodeCertificateProvider(opts, NullLogger<NodeCertificateProvider>.Instance);
        var fp2 = provider2.GetFormattedSha256Fingerprint();
        Assert.Equal(fp1, fp2);
    }

    [Fact]
    public async Task TlsConnection_RequiresHostApproval_HandlesRejectThenApproveAndPinsFingerprint()
    {
        var (_, hostHistory) = CreateTempRepositories();
        var (viewerDevices, viewerHistory) = CreateTempRepositories();
        using var certProvider = TestSecurityFixtures.CreateIsolatedCertificateProvider(_tempDirs);

        bool shouldApprove = false;
        var approvalSpy = new TestSecurityFixtures.DelegateApprovalService(_ =>
            shouldApprove
                ? new HostApprovalDecision(true)
                : new HostApprovalDecision(false, "Ditolak oleh operator Host."));

        var hostOptions = new RemoteDeskOptions
        {
            DeviceName = "PC-HOST-APPROVAL",
            TcpControlPort = 0,
            RequireHostApproval = true
        };
        var viewerOptions = new RemoteDeskOptions
        {
            DeviceName = "PC-VIEWER-ADMIN",
            AllowLoopbackConnections = true,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        };
        var stubNet = new TestNetworkStub();

        await using var host = new HostBackgroundService(
            hostOptions, stubNet, hostHistory, new EmptyCaptureFactory(), new NoOpInputInjector(),
            certProvider, approvalSpy, TestSecurityFixtures.AlwaysApproveFileTransfer(), NullLogger<HostBackgroundService>.Instance, IPAddress.Loopback);

        await using var viewer = new ViewerSessionManager(
            viewerOptions, stubNet, viewerDevices, viewerHistory, NullLogger<ViewerSessionManager>.Instance);

        await host.StartHostAsync();

        // 1. Host rejects
        var rejected = await viewer.ConnectAsync($"127.0.0.1:{host.ListeningPort}");
        Assert.False(rejected.Succeeded);
        Assert.Contains("Ditolak", rejected.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, approvalSpy.CallCount);

        // 2. Host approves
        shouldApprove = true;
        var approved = await viewer.ConnectAsync($"127.0.0.1:{host.ListeningPort}");
        Assert.True(approved.Succeeded, approved.Message);
        Assert.NotNull(approved.Session);
        Assert.StartsWith("TLS 1.", approved.Session!.SecurityProtocol);
        Assert.Equal("Host Approval", approved.Session.AuthMethod);

        // Verify TOFU certificate fingerprint was pinned in SQLite
        var savedDevice = await viewerDevices.GetByIpAsync("127.0.0.1");
        Assert.NotNull(savedDevice);
        Assert.Equal(certProvider.GetFormattedSha256Fingerprint(), savedDevice!.CertFingerprint);

        await viewer.DisconnectAsync(approved.Session.SessionId);
    }

    [Fact]
    public async Task TlsConnection_UnattendedPassword_WrongRejectedAndCorrectBypassesApprovalPopup()
    {
        var (_, hostHistory) = CreateTempRepositories();
        var (viewerDevices, viewerHistory) = CreateTempRepositories();
        using var certProvider = TestSecurityFixtures.CreateIsolatedCertificateProvider(_tempDirs);

        var approvalSpy = new TestSecurityFixtures.DelegateApprovalService(_ =>
            new HostApprovalDecision(false, "Should not be prompted for valid unattended password"));

        var hostOptions = new RemoteDeskOptions
        {
            DeviceName = "PC-SERVER-UNATTENDED",
            TcpControlPort = 0,
            RequireHostApproval = true,
            EnableUnattendedAccess = true,
            UnattendedPasswordHash = PasswordHasher.HashPassword("CorpAdmin#9988")
        };
        var viewerOptions = new RemoteDeskOptions
        {
            DeviceName = "PC-IT-SUPPORT",
            AllowLoopbackConnections = true,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        };
        var stubNet = new TestNetworkStub();

        await using var host = new HostBackgroundService(
            hostOptions, stubNet, hostHistory, new EmptyCaptureFactory(), new NoOpInputInjector(),
            certProvider, approvalSpy, TestSecurityFixtures.AlwaysApproveFileTransfer(), NullLogger<HostBackgroundService>.Instance, IPAddress.Loopback);

        await using var viewer = new ViewerSessionManager(
            viewerOptions, stubNet, viewerDevices, viewerHistory, NullLogger<ViewerSessionManager>.Instance);

        await host.StartHostAsync();

        // Wrong password must fail without invoking approval popup
        var wrong = await viewer.ConnectAsync($"127.0.0.1:{host.ListeningPort}", accessPassword: "WrongPassword!");
        Assert.False(wrong.Succeeded);
        Assert.Contains("Password", wrong.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, approvalSpy.CallCount);

        // Correct password succeeds automatically via TLS without popup
        var ok = await viewer.ConnectAsync($"127.0.0.1:{host.ListeningPort}", accessPassword: "CorpAdmin#9988");
        Assert.True(ok.Succeeded, ok.Message);
        Assert.Equal("Unattended Password", ok.Session!.AuthMethod);
        Assert.Equal(0, approvalSpy.CallCount);

        await viewer.DisconnectAsync(ok.Session.SessionId);
    }

    [Fact]
    public async Task TlsConnection_TofuCertificateMismatch_BlocksConnection()
    {
        var (_, hostHistory) = CreateTempRepositories();
        var (viewerDevices, viewerHistory) = CreateTempRepositories();
        using var certProvider = TestSecurityFixtures.CreateIsolatedCertificateProvider(_tempDirs);

        // Pre-pin a different certificate fingerprint in Viewer SQLite for 127.0.0.1
        await viewerDevices.UpsertAsync(new DeviceInfo
        {
            DeviceName = "OLD-HOST",
            IpAddress = "127.0.0.1",
            Port = 49153,
            CertFingerprint = "AA:BB:CC:DD:EE:FF:00:11:22:33:44:55:66:77:88:99:AA:BB:CC:DD:EE:FF:00:11:22:33:44:55:66:77:88:99"
        });

        var hostOptions = new RemoteDeskOptions { DeviceName = "PC-SPOOFED", TcpControlPort = 0, RequireHostApproval = false };
        var viewerOptions = new RemoteDeskOptions { DeviceName = "PC-VIEWER", AllowLoopbackConnections = true, ConnectTimeout = TimeSpan.FromSeconds(5) };
        var stubNet = new TestNetworkStub();

        await using var host = new HostBackgroundService(
            hostOptions, stubNet, hostHistory, new EmptyCaptureFactory(), new NoOpInputInjector(),
            certProvider, TestSecurityFixtures.AlwaysApprove(), TestSecurityFixtures.AlwaysApproveFileTransfer(), NullLogger<HostBackgroundService>.Instance, IPAddress.Loopback);

        await using var viewer = new ViewerSessionManager(
            viewerOptions, stubNet, viewerDevices, viewerHistory, NullLogger<ViewerSessionManager>.Instance);

        await host.StartHostAsync();

        var result = await viewer.ConnectAsync($"127.0.0.1:{host.ListeningPort}");

        Assert.False(result.Succeeded);
        Assert.Contains("Sertifikat TLS", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(result.RequiresCertificateTrustConfirmation);
        Assert.False(string.IsNullOrWhiteSpace(result.ObservedCertFingerprint));
        Assert.Equal(0, viewer.ActiveSessionCount);

        // Once user explicitly trusts the updated certificate, reconnect succeeds cleanly
        await viewer.TrustCertificateAsync("127.0.0.1", result.ObservedCertFingerprint!);
        var retry = await viewer.ConnectAsync($"127.0.0.1:{host.ListeningPort}");
        Assert.True(retry.Succeeded, retry.Message);
        await viewer.DisconnectAsync(retry.Session!.SessionId);
    }

    [Fact]
    public async Task SettingsViewModel_SetUnattendedPassword_AutoEnablesPersistsAndAuthenticatesImmediately()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"remotedesk_unatt_vm_{Guid.NewGuid():N}.db");
        _tempFiles.Add(dbPath);
        var factory = new SqliteConnectionFactory(dbPath);
        var init = new SqliteDatabaseInitializer(factory, NullLogger<SqliteDatabaseInitializer>.Instance);
        var settingsRepo = new SqliteSettingsRepository(factory, init);
        var activityRepo = new SqliteActivityLogRepository(factory, init);
        var hostHistory = new SqliteConnectionHistoryRepository(factory, init);
        var (viewerDevices, viewerHistory) = CreateTempRepositories();

        using var certProvider = TestSecurityFixtures.CreateIsolatedCertificateProvider(_tempDirs);
        var hostOptions = new RemoteDeskOptions { TcpControlPort = 0, DeviceName = "HOST-UNATT-VM" };

        var vm = new SettingsViewModel(
            settingsRepo,
            certProvider,
            activityRepo,
            hostOptions,
            NullLogger<SettingsViewModel>.Instance);

        // User only clicks "Setel Password" (without separate Save Settings click)
        await vm.SetUnattendedPasswordAsync("Corporate#2026", "Corporate#2026");

        Assert.True(vm.EnableUnattendedAccess);
        Assert.True(hostOptions.EnableUnattendedAccess);
        Assert.False(string.IsNullOrWhiteSpace(hostOptions.UnattendedPasswordHash));
        Assert.Equal("True", await settingsRepo.GetAsync(nameof(RemoteDeskOptions.EnableUnattendedAccess)));

        // Verify Host accepts Unattended Password immediately without requiring Host approval popup
        var viewerOptions = new RemoteDeskOptions { AllowLoopbackConnections = true, DeviceName = "VIEWER-UNATT-VM" };
        await using var host = new HostBackgroundService(
            hostOptions,
            new TestNetworkStub(),
            hostHistory,
            new EmptyCaptureFactory(),
            new NoOpInputInjector(),
            certProvider,
            new TestSecurityFixtures.DelegateApprovalService(_ => new HostApprovalDecision(false, "Approval popup should not be called")),
            TestSecurityFixtures.AlwaysApproveFileTransfer(),
            NullLogger<HostBackgroundService>.Instance,
            IPAddress.Loopback);

        await using var viewer = new ViewerSessionManager(
            viewerOptions,
            new TestNetworkStub(),
            viewerDevices,
            viewerHistory,
            NullLogger<ViewerSessionManager>.Instance);

        await host.StartHostAsync();

        var conn = await viewer.ConnectAsync($"127.0.0.1:{host.ListeningPort}", accessPassword: "Corporate#2026");
        Assert.True(conn.Succeeded, conn.Message);
        Assert.Equal("Unattended Password", conn.Session?.AuthMethod);

        await viewer.DisconnectAsync(conn.Session!.SessionId);
    }

    private (SqliteDeviceRepository Devices, SqliteConnectionHistoryRepository History) CreateTempRepositories()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"remotedesk_sec_{Guid.NewGuid():N}.db");
        _tempFiles.Add(dbPath);

        var factory = new SqliteConnectionFactory(dbPath);
        var init = new SqliteDatabaseInitializer(factory, NullLogger<SqliteDatabaseInitializer>.Instance);
        return (
            new SqliteDeviceRepository(factory, init),
            new SqliteConnectionHistoryRepository(factory, init));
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
