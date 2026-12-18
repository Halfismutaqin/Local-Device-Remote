using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Configuration;
using RemoteDesk.Core.Models;
using RemoteDesk.Network.Security;

namespace RemoteDesk.Tests;

internal static class TestSecurityFixtures
{
    public static NodeCertificateProvider CreateIsolatedCertificateProvider(List<string> tempDirs)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"remotedesk_cert_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        tempDirs.Add(dir);
        var opts = new RemoteDeskOptions { DataDirectory = dir, DeviceName = "TEST-NODE" };
        return new NodeCertificateProvider(opts, NullLogger<NodeCertificateProvider>.Instance);
    }

    public sealed class DelegateApprovalService(Func<HostApprovalRequest, HostApprovalDecision> handler) : IHostApprovalService
    {
        public int CallCount { get; private set; }
        public HostApprovalRequest? LastRequest { get; private set; }

        public Task<HostApprovalDecision> RequestApprovalAsync(HostApprovalRequest request, CancellationToken cancellationToken = default)
        {
            CallCount++;
            LastRequest = request;
            return Task.FromResult(handler(request));
        }
    }

    public static IHostApprovalService AlwaysApprove() =>
        new DelegateApprovalService(_ => new HostApprovalDecision(true));

    public sealed class DelegateFileTransferApprovalService(Func<FileTransferApprovalRequest, FileTransferApprovalDecision> handler)
        : IFileTransferApprovalService
    {
        public int CallCount { get; private set; }
        public FileTransferApprovalRequest? LastRequest { get; private set; }

        public Task<FileTransferApprovalDecision> RequestApprovalAsync(
            FileTransferApprovalRequest request,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            LastRequest = request;
            return Task.FromResult(handler(request));
        }
    }

    public static IFileTransferApprovalService AlwaysApproveFileTransfer(string? saveDirOverride = null) =>
        new DelegateFileTransferApprovalService(_ => new FileTransferApprovalDecision(true, SaveDirectoryOverride: saveDirOverride));

    public static void CleanupDirectories(IEnumerable<string> dirs)
    {
        foreach (var dir in dirs)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch
            {
                // Best effort
            }
        }
    }
}
