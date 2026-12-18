using System.IO;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteDesk.App.Services;
using RemoteDesk.App.ViewModels;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Configuration;
using RemoteDesk.Core.Models;
using RemoteDesk.Data;
using RemoteDesk.Data.Repositories;
using RemoteDesk.Host;
using RemoteDesk.Host.Capture;
using RemoteDesk.Host.Input;
using RemoteDesk.Viewer;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class DashboardViewModelTests : IDisposable
{
    private readonly string _tempDbPath;
    private readonly List<string> _tempDirs = new();
    private readonly RemoteDesk.Network.Security.NodeCertificateProvider _certProvider;
    private readonly DashboardViewModel _viewModel;
    private readonly HostBackgroundService _hostService;
    private readonly StubDiscoveryService _discoveryService;

    public DashboardViewModelTests()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), $"remotedesk_vm_test_{Guid.NewGuid():N}.db");
        _certProvider = TestSecurityFixtures.CreateIsolatedCertificateProvider(_tempDirs);
        var options = new RemoteDeskOptions
        {
            DeviceName = "TEST-HOST-PC",
            TcpControlPort = 0, // Ephemeral TCP port for isolated unit tests
            UdpDiscoveryPort = 49152
        };

        var factory = new SqliteConnectionFactory(_tempDbPath);
        var initializer = new SqliteDatabaseInitializer(factory, NullLogger<SqliteDatabaseInitializer>.Instance);
        var deviceRepo = new SqliteDeviceRepository(factory, initializer);
        var historyRepo = new SqliteConnectionHistoryRepository(factory, initializer);
        var fakeNetwork = new StubNetworkInterfaceService("192.168.1.10");

        _hostService = new HostBackgroundService(options, fakeNetwork, historyRepo, new NoOpCaptureFactory(), new NoOpInputInjector(), _certProvider, TestSecurityFixtures.AlwaysApprove(), TestSecurityFixtures.AlwaysApproveFileTransfer(), NullLogger<HostBackgroundService>.Instance, System.Net.IPAddress.Loopback);
        var viewerManager = new ViewerSessionManager(options, fakeNetwork, deviceRepo, historyRepo, NullLogger<ViewerSessionManager>.Instance);
        _discoveryService = new StubDiscoveryService();

        _viewModel = new DashboardViewModel(
            deviceRepo,
            fakeNetwork,
            _hostService,
            viewerManager,
            _discoveryService,
            new NoOpWindowService(),
            options,
            NullLogger<DashboardViewModel>.Instance);
    }

    [Fact]
    public async Task AddManualDevice_ValidLanIp_SavesAndAppearsInFilteredList()
    {
        await _hostService.StartHostAsync();
        await _viewModel.InitializeAsync();

        _viewModel.NewDeviceName = "PC-ACCOUNTING";
        _viewModel.NewDeviceIp = "192.168.1.55";
        await _viewModel.AddManualDeviceCommand.ExecuteAsync(null);

        Assert.False(_viewModel.IsFeedbackError);
        Assert.Equal(1, _viewModel.SavedDevicesCount);
        Assert.Single(_viewModel.FilteredDevices);
        Assert.Equal("PC-ACCOUNTING", _viewModel.FilteredDevices[0].DeviceName);
        Assert.Equal("192.168.1.55", _viewModel.FilteredDevices[0].IpAddress);
    }

    [Fact]
    public async Task ConnectToTarget_RejectsSelfIpAndPublicIp()
    {
        await _viewModel.InitializeAsync();

        _viewModel.TargetIpInput = "192.168.1.10";
        await _viewModel.ConnectToTargetCommand.ExecuteAsync(null);
        Assert.True(_viewModel.IsFeedbackError);
        Assert.Contains("komputer ini sendiri", _viewModel.FeedbackMessage);

        _viewModel.TargetIpInput = "8.8.8.8";
        await _viewModel.ConnectToTargetCommand.ExecuteAsync(null);
        Assert.True(_viewModel.IsFeedbackError);
        Assert.Contains("bukan IP jaringan lokal", _viewModel.FeedbackMessage);
    }

    [Fact]
    public async Task ToggleHostState_SwitchesBetweenReadyAndPaused()
    {
        await _hostService.StartHostAsync();
        await _viewModel.InitializeAsync();
        Assert.Equal(HostServiceState.Ready, _viewModel.HostState);

        await _viewModel.ToggleHostStateCommand.ExecuteAsync(null);
        Assert.Equal(HostServiceState.Paused, _viewModel.HostState);

        await _viewModel.ToggleHostStateCommand.ExecuteAsync(null);
        Assert.Equal(HostServiceState.Ready, _viewModel.HostState);
    }

    [Fact]
    public async Task RefreshDevices_TriggersLanScan()
    {
        await _viewModel.InitializeAsync();
        await _viewModel.RefreshDevicesCommand.ExecuteAsync(null);

        Assert.Equal(1, _discoveryService.ScanCount);
        Assert.True(_viewModel.IsDiscoveryActive);
    }

    public void Dispose()
    {
        _hostService.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        _certProvider.Dispose();
        SqliteConnection.ClearAllPools();
        if (File.Exists(_tempDbPath))
        {
            File.Delete(_tempDbPath);
        }

        TestSecurityFixtures.CleanupDirectories(_tempDirs);
    }

    private sealed class StubNetworkInterfaceService(string localIp) : INetworkInterfaceService
    {
        public IReadOnlyList<LanAdapterInfo> GetActiveLanAdapters() =>
        [
            new LanAdapterInfo("Ethernet", "Intel LAN", localIp, "255.255.255.0", "192.168.1.255", false)
        ];

        public string GetPrimaryLocalIpAddress() => localIp;

        public LocalEndpointInfo GetLocalEndpointInfo(string deviceId, int controlPort, int discoveryPort, HostServiceState hostState) =>
            new()
            {
                DeviceId = deviceId,
                MachineName = deviceId,
                PrimaryIpAddress = localIp,
                AllLocalIpAddresses = [localIp],
                ControlPort = controlPort,
                DiscoveryPort = discoveryPort,
                HostState = hostState
            };
    }

    private sealed class StubDiscoveryService : IDeviceDiscoveryService
    {
        public bool IsRunning => true;
        public string LocalNodeId => "test-node-1";
        public string StatusMessage => "UDP Discovery aktif di port 49152";
        public int ScanCount { get; private set; }

        public event EventHandler<DeviceInfo>? DeviceUpdated { add { } remove { } }
        public event EventHandler? DevicesChanged { add { } remove { } }
        public event EventHandler<DiscoveryStateChangedEventArgs>? StateChanged { add { } remove { } }

        public Task TriggerScanAsync(CancellationToken cancellationToken = default)
        {
            ScanCount++;
            return Task.CompletedTask;
        }

        public Task BroadcastAnnounceAsync(bool acceptingConnections, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task BroadcastGoodbyeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NoOpWindowService : IRemoteSessionWindowService
    {
        public void OpenOrActivateSessionWindow(ActiveSessionInfo session) { }
    }

    private sealed class NoOpCaptureFactory : IScreenCaptureFactory
    {
        public IReadOnlyList<MonitorDescriptor> GetMonitors() => Array.Empty<MonitorDescriptor>();
        public IScreenCaptureSession CreateCaptureSession(int monitorIndex, int targetFps) => throw new NotSupportedException();
    }

    private sealed class NoOpInputInjector : IInputInjector
    {
        public void Inject(in RemoteInputEvent inputEvent, MonitorInfo? activeMonitor) { }
        public void ReleaseAllHeldInputs() { }
    }
}
