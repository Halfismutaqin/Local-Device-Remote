using System.Collections.Concurrent;
using System.IO;
using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Configuration;
using RemoteDesk.Core.Models;
using RemoteDesk.Data;
using RemoteDesk.Data.Repositories;
using RemoteDesk.Host;
using RemoteDesk.Host.Capture;
using RemoteDesk.Host.FileTransfer;
using RemoteDesk.Host.Input;
using RemoteDesk.Network.Transport;
using RemoteDesk.Viewer;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class FileTransferTests : IDisposable
{
    private readonly List<string> _tempFiles = new();
    private readonly List<string> _tempDirs = new();

    [Fact]
    public void FileChunkSerializer_RoundTrip_PreservesGuidOffsetAndPayload()
    {
        var id = Guid.NewGuid();
        var data = new byte[64 * 1024];
        new Random(123).NextBytes(data);

        var bytes = FileChunkSerializer.Serialize(id, 131072, data);
        var ok = FileChunkSerializer.TryDeserialize(bytes, out var parsed);

        Assert.True(ok);
        Assert.Equal(id, parsed.TransferId);
        Assert.Equal(131072, parsed.Offset);
        Assert.Equal(data, parsed.Data);
    }

    [Theory]
    [InlineData("../../Windows/System32/evil.exe", "evil.exe")]
    [InlineData("C:\\Temp\\report.pdf", "report.pdf")]
    [InlineData("..", "")]
    [InlineData("   ", "")]
    public void SanitizeFileName_PreventsPathTraversal(string input, string expected)
    {
        Assert.Equal(expected, HostFileTransferHandler.SanitizeFileName(input));
    }

    [Fact]
    public async Task EndToEnd_UploadDownloadAndDirectoryListing_WithApprovalAndSha256Integrity()
    {
        var (_, hostHistory) = CreateTempRepositories();
        var (viewerDevices, viewerHistory) = CreateTempRepositories();
        using var certProvider = TestSecurityFixtures.CreateIsolatedCertificateProvider(_tempDirs);

        var workspaceDir = Path.Combine(Path.GetTempPath(), $"remotedesk_ft_{Guid.NewGuid():N}");
        var hostSaveDir = Path.Combine(workspaceDir, "HostInbox");
        var viewerDownloadDir = Path.Combine(workspaceDir, "ViewerDownloads");
        Directory.CreateDirectory(hostSaveDir);
        Directory.CreateDirectory(viewerDownloadDir);
        _tempDirs.Add(workspaceDir);

        // Create a 300 KB random binary file (> 4 chunks of 64 KB)
        var sourceFilePath = Path.Combine(workspaceDir, "enterprise-report.bin");
        var sourceBytes = new byte[300 * 1024];
        new Random(999).NextBytes(sourceBytes);
        await File.WriteAllBytesAsync(sourceFilePath, sourceBytes);

        bool approveTransfers = false;
        var approvalSpy = new TestSecurityFixtures.DelegateFileTransferApprovalService(req =>
            approveTransfers
                ? new FileTransferApprovalDecision(true, SaveDirectoryOverride: hostSaveDir)
                : new FileTransferApprovalDecision(false, "Ditolak oleh penerima."));

        var hostOptions = new RemoteDeskOptions { DeviceName = "PC-FT-HOST", TcpControlPort = 0, RequireHostApproval = false };
        var viewerOptions = new RemoteDeskOptions { DeviceName = "PC-FT-VIEWER", AllowLoopbackConnections = true, ConnectTimeout = TimeSpan.FromSeconds(5) };
        var stubNet = new TestNetworkStub();

        await using var host = new HostBackgroundService(
            hostOptions, stubNet, hostHistory, new EmptyCaptureFactory(), new NoOpInputInjector(),
            certProvider, TestSecurityFixtures.AlwaysApprove(), approvalSpy,
            NullLogger<HostBackgroundService>.Instance, IPAddress.Loopback);

        await using var viewer = new ViewerSessionManager(
            viewerOptions, stubNet, viewerDevices, viewerHistory, NullLogger<ViewerSessionManager>.Instance);

        await host.StartHostAsync();

        var conn = await viewer.ConnectAsync($"127.0.0.1:{host.ListeningPort}");
        Assert.True(conn.Succeeded, conn.Message);
        var sessionId = conn.Session!.SessionId;

        var progressHistory = new ConcurrentQueue<FileTransferProgressInfo>();
        viewer.FileTransferUpdated += (_, info) => progressHistory.Enqueue(info);

        // 1. Upload rejected by recipient
        var rejectedUpload = await viewer.UploadFileAsync(sessionId, sourceFilePath);
        Assert.False(rejectedUpload.Succeeded);
        Assert.Contains("Ditolak", rejectedUpload.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetFiles(hostSaveDir));

        // 2. Upload approved by recipient -> multi-chunk transfer + SHA-256 verified
        approveTransfers = true;
        var approvedUpload = await viewer.UploadFileAsync(sessionId, sourceFilePath);
        Assert.True(approvedUpload.Succeeded, approvedUpload.Message);

        // Wait briefly for Host to finish atomic rename of uploaded file
        var uploadedPath = Path.Combine(hostSaveDir, "enterprise-report.bin");
        await WaitUntilFileExistsAsync(uploadedPath, TimeSpan.FromSeconds(5));
        var uploadedBytes = await File.ReadAllBytesAsync(uploadedPath);
        Assert.Equal(sourceBytes, uploadedBytes);
        Assert.Contains(progressHistory, p => p.Direction == FileTransferDirection.Upload && p.State == FileTransferState.Completed && p.ProgressPercent >= 100.0);

        // 3. List remote directory on Host
        var listing = await viewer.ListRemoteDirectoryAsync(sessionId, hostSaveDir);
        Assert.Null(listing.ErrorMessage);
        Assert.Contains(listing.Entries, e => !e.IsDirectory && e.Name == "enterprise-report.bin" && e.SizeBytes == sourceBytes.Length);

        // 4. Download file back from Host -> Viewer with SHA-256 verification
        var downloadedPath = Path.Combine(viewerDownloadDir, "downloaded-report.bin");
        var downloadResult = await viewer.DownloadFileAsync(sessionId, uploadedPath, downloadedPath);
        Assert.True(downloadResult.Succeeded, downloadResult.Message);
        Assert.True(File.Exists(downloadedPath));

        var downloadedBytes = await File.ReadAllBytesAsync(downloadedPath);
        Assert.Equal(sourceBytes, downloadedBytes);
        Assert.Contains(progressHistory, p => p.Direction == FileTransferDirection.Download && p.State == FileTransferState.Completed && p.ProgressPercent >= 100.0);

        await viewer.DisconnectAsync(sessionId);
    }

    [Fact]
    public void WindowsActiveTargetDirectoryResolver_ReturnsValidExistingDirectory()
    {
        var resolver = new WindowsActiveTargetDirectoryResolver(NullLogger<WindowsActiveTargetDirectoryResolver>.Instance);
        var resolved = resolver.ResolveTargetDirectory(activeMonitor: null, dropNormalizedX: null, dropNormalizedY: null);

        Assert.False(string.IsNullOrWhiteSpace(resolved));
        Assert.True(Directory.Exists(resolved));
    }

    [Fact]
    public async Task EndToEnd_ContextAwareDropAndPaste_RoutesToDesktopOrActiveExplorer_AndReplacesFile()
    {
        var (_, hostHistory) = CreateTempRepositories();
        var (viewerDevices, viewerHistory) = CreateTempRepositories();
        using var certProvider = TestSecurityFixtures.CreateIsolatedCertificateProvider(_tempDirs);

        var rootDir = Path.Combine(Path.GetTempPath(), $"remotedesk_ctx_{Guid.NewGuid():N}");
        var simulatedDesktop = Path.Combine(rootDir, "Desktop");
        var simulatedExplorer = Path.Combine(rootDir, "ExplorerFolder");
        var viewerFolder = Path.Combine(rootDir, "ViewerLocal");
        Directory.CreateDirectory(simulatedDesktop);
        Directory.CreateDirectory(simulatedExplorer);
        Directory.CreateDirectory(viewerFolder);
        _tempDirs.Add(rootDir);

        // Pre-existing file in Explorer folder that must be REPLACED
        var existingExplorerFile = Path.Combine(simulatedExplorer, "dokumen.txt");
        await File.WriteAllTextAsync(existingExplorerFile, "VERSI-LAMA");

        // File on Viewer PC to copy-paste / drag-drop
        var viewerFileV1 = Path.Combine(viewerFolder, "dokumen.txt");
        await File.WriteAllTextAsync(viewerFileV1, "VERSI-BARU-REPLACED-2026");

        var resolverSpy = new StubActiveDirectoryResolver(simulatedDesktop);
        var approvalSpy = new TestSecurityFixtures.DelegateFileTransferApprovalService(_ =>
            new FileTransferApprovalDecision(true));

        var hostOptions = new RemoteDeskOptions { DeviceName = "PC-CTX-HOST", TcpControlPort = 0, RequireHostApproval = false };
        var viewerOptions = new RemoteDeskOptions { DeviceName = "PC-CTX-VIEWER", AllowLoopbackConnections = true, ConnectTimeout = TimeSpan.FromSeconds(5) };
        var stubNet = new TestNetworkStub();

        await using var host = new HostBackgroundService(
            hostOptions, stubNet, hostHistory, new EmptyCaptureFactory(), new NoOpInputInjector(),
            certProvider, TestSecurityFixtures.AlwaysApprove(), approvalSpy,
            NullLogger<HostBackgroundService>.Instance, IPAddress.Loopback, resolverSpy);

        await using var viewer = new ViewerSessionManager(
            viewerOptions, stubNet, viewerDevices, viewerHistory, NullLogger<ViewerSessionManager>.Instance);

        await host.StartHostAsync();
        var conn = await viewer.ConnectAsync($"127.0.0.1:{host.ListeningPort}");
        Assert.True(conn.Succeeded, conn.Message);
        var sessionId = conn.Session!.SessionId;

        // Case 1: Host has Desktop active -> Ctrl+V paste goes to Desktop
        var pasteToDesktop = await viewer.UploadFileAsync(sessionId, viewerFileV1, new FileUploadOptions(
            UseActiveContextDirectory: true,
            OverwriteExisting: true));

        Assert.True(pasteToDesktop.Succeeded, pasteToDesktop.Message);
        Assert.Equal(simulatedDesktop, pasteToDesktop.ResolvedRemoteDirectory);
        var desktopFile = Path.Combine(simulatedDesktop, "dokumen.txt");
        await WaitUntilFileExistsAsync(desktopFile, TimeSpan.FromSeconds(5));
        Assert.Equal("VERSI-BARU-REPLACED-2026", await File.ReadAllTextAsync(desktopFile));
        Assert.False(approvalSpy.LastRequest!.WillOverwriteExisting);

        // Case 2: Host opens File Explorer folder with existing 'dokumen.txt' -> Drag & Drop replaces it!
        resolverSpy.ActiveDirectory = simulatedExplorer;
        var dropToExplorer = await viewer.UploadFileAsync(sessionId, viewerFileV1, new FileUploadOptions(
            UseActiveContextDirectory: true,
            OverwriteExisting: true,
            DropNormalizedX: 0.65f,
            DropNormalizedY: 0.40f));

        Assert.True(dropToExplorer.Succeeded, dropToExplorer.Message);
        Assert.Equal(simulatedExplorer, dropToExplorer.ResolvedRemoteDirectory);
        Assert.Equal(0.65f, resolverSpy.LastDropX);
        Assert.Equal(0.40f, resolverSpy.LastDropY);
        Assert.True(approvalSpy.LastRequest!.WillOverwriteExisting);
        Assert.Equal(simulatedExplorer, approvalSpy.LastRequest.TargetDirectory);

        // Wait briefly for atomic replace & Shell notification
        await WaitUntilFileContentEqualsAsync(existingExplorerFile, "VERSI-BARU-REPLACED-2026", TimeSpan.FromSeconds(5));
        Assert.Single(Directory.GetFiles(simulatedExplorer)); // Replaced in-place, no "dokumen (1).txt" duplicate!
        Assert.True(resolverSpy.NotifiedCount >= 2);

        await viewer.DisconnectAsync(sessionId);
    }

    private static async Task WaitUntilFileContentEqualsAsync(string path, string expectedContent, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path))
            {
                try
                {
                    if (string.Equals(await File.ReadAllTextAsync(path), expectedContent, StringComparison.Ordinal))
                    {
                        return;
                    }
                }
                catch (IOException)
                {
                    // File mid-rename
                }
            }
            await Task.Delay(25);
        }

        throw new TimeoutException($"File at {path} did not reach expected replaced content in time.");
    }

    private static async Task WaitUntilFileExistsAsync(string path, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path))
            {
                return;
            }
            await Task.Delay(25);
        }

        throw new TimeoutException($"Timed out waiting for uploaded file at {path}");
    }

    private (SqliteDeviceRepository Devices, SqliteConnectionHistoryRepository History) CreateTempRepositories()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"remotedesk_ft_db_{Guid.NewGuid():N}.db");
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

    private sealed class StubActiveDirectoryResolver(string initialDir) : IActiveTargetDirectoryResolver
    {
        public string ActiveDirectory { get; set; } = initialDir;
        public float? LastDropX { get; private set; }
        public float? LastDropY { get; private set; }
        public int NotifiedCount { get; private set; }

        public string ResolveTargetDirectory(MonitorInfo? activeMonitor, float? dropNormalizedX, float? dropNormalizedY)
        {
            LastDropX = dropNormalizedX;
            LastDropY = dropNormalizedY;
            return ActiveDirectory;
        }

        public void NotifyFilePlaced(string directoryPath, string fullFilePath)
        {
            NotifiedCount++;
        }
    }
}
