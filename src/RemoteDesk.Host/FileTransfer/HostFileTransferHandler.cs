using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Models;
using RemoteDesk.Network.Transport;

namespace RemoteDesk.Host.FileTransfer;

/// <summary>
/// Handles Host-side directory listing, Upload reception (with recipient approval + SHA-256 verification),
/// Download streaming (with Host approval + cancel support), and automatic cleanup of partial files.
/// </summary>
public sealed class HostFileTransferHandler : IAsyncDisposable
{
    private readonly FrameStream _frameStream;
    private readonly IFileTransferApprovalService _approvalService;
    private readonly IActiveTargetDirectoryResolver _directoryResolver;
    private readonly Func<MonitorInfo?> _getActiveMonitor;
    private readonly string _remoteDeviceName;
    private readonly string _remoteUserName;
    private readonly string _remoteIpAddress;
    private readonly string _defaultSaveDirectory;
    private readonly ILogger _logger;

    private readonly ConcurrentDictionary<Guid, IncomingUploadState> _uploads = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _downloads = new();

    public HostFileTransferHandler(
        FrameStream frameStream,
        IFileTransferApprovalService approvalService,
        IActiveTargetDirectoryResolver directoryResolver,
        Func<MonitorInfo?> getActiveMonitor,
        string remoteDeviceName,
        string remoteUserName,
        string remoteIpAddress,
        ILogger logger,
        string? defaultSaveDirectory = null)
    {
        _frameStream = frameStream;
        _approvalService = approvalService;
        _directoryResolver = directoryResolver;
        _getActiveMonitor = getActiveMonitor;
        _remoteDeviceName = remoteDeviceName;
        _remoteUserName = remoteUserName;
        _remoteIpAddress = remoteIpAddress;
        _logger = logger;
        _defaultSaveDirectory = string.IsNullOrWhiteSpace(defaultSaveDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "LDR")
            : defaultSaveDirectory;
    }

    public Task HandleControlAsync(FileControlMessage message, CancellationToken sessionToken)
    {
        return message.Action switch
        {
            FileControlAction.ListDirectoryRequest => HandleListDirectoryAsync(message, sessionToken),
            FileControlAction.UploadOffer => HandleUploadOfferAsync(message, sessionToken),
            FileControlAction.DownloadRequest => HandleDownloadRequestAsync(message, sessionToken),
            FileControlAction.TransferComplete => HandleUploadCompleteAsync(message, sessionToken),
            FileControlAction.TransferCancel => HandleCancelAsync(message),
            _ => Task.CompletedTask
        };
    }

    public async Task HandleChunkAsync(FileChunkPacket chunk, CancellationToken sessionToken)
    {
        if (!_uploads.TryGetValue(chunk.TransferId, out var upload))
        {
            return;
        }

        try
        {
            await upload.WriteChunkAsync(chunk.Data, sessionToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error writing upload chunk for transfer {TransferId}", chunk.TransferId);
            await AbortUploadAsync(chunk.TransferId, $"Gagal menulis file: {ex.Message}", notifyPeer: true, sessionToken).ConfigureAwait(false);
        }
    }

    private async Task HandleListDirectoryAsync(FileControlMessage req, CancellationToken ct)
    {
        var entries = new List<RemoteFileEntry>();
        string currentPath = req.Path?.Trim() ?? string.Empty;
        string? parentPath = null;
        string? error = null;

        try
        {
            if (string.IsNullOrEmpty(currentPath))
            {
                // Root view: quick user folders + ready logical drives
                TryAddShortcut(entries, "Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
                TryAddShortcut(entries, "Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
                TryAddShortcut(entries, "Downloads", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"));

                foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady))
                {
                    var label = string.IsNullOrWhiteSpace(drive.VolumeLabel)
                        ? drive.Name
                        : $"{drive.Name} ({drive.VolumeLabel})";
                    entries.Add(new RemoteFileEntry(label, drive.RootDirectory.FullName, true, 0, DateTimeOffset.UtcNow));
                }
            }
            else if (Directory.Exists(currentPath))
            {
                var dirInfo = new DirectoryInfo(currentPath);
                parentPath = dirInfo.Parent?.FullName ?? string.Empty;

                foreach (var subDir in dirInfo.EnumerateDirectories().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        entries.Add(new RemoteFileEntry(subDir.Name, subDir.FullName, true, 0, subDir.LastWriteTimeUtc));
                    }
                    catch
                    {
                        // Skip restricted entries
                    }
                }

                foreach (var file in dirInfo.EnumerateFiles().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        entries.Add(new RemoteFileEntry(file.Name, file.FullName, false, file.Length, file.LastWriteTimeUtc));
                    }
                    catch
                    {
                        // Skip restricted entries
                    }
                }
            }
            else
            {
                error = $"Folder '{currentPath}' tidak ditemukan di komputer Host.";
            }
        }
        catch (UnauthorizedAccessException)
        {
            error = $"Akses ditolak ke folder '{currentPath}'.";
        }
        catch (Exception ex)
        {
            error = $"Gagal membaca folder: {ex.Message}";
        }

        await SendControlAsync(new FileControlMessage
        {
            Action = FileControlAction.ListDirectoryResponse,
            RequestId = req.RequestId,
            Path = currentPath,
            ParentPath = parentPath,
            Entries = entries,
            Accepted = error is null,
            Reason = error
        }, ct).ConfigureAwait(false);
    }

    private Task HandleUploadOfferAsync(FileControlMessage offer, CancellationToken sessionToken)
    {
        // Run approval asynchronously so main Host read loop never stalls while user responds
        _ = Task.Run(async () =>
        {
            if (!Guid.TryParse(offer.TransferId, out var transferGuid))
            {
                return;
            }

            var safeFileName = SanitizeFileName(offer.FileName);
            if (string.IsNullOrWhiteSpace(safeFileName) || offer.FileSizeBytes < 0)
            {
                await SendDecisionAsync(offer.TransferId, false, "Nama atau ukuran file tidak valid.", null, 0, sessionToken).ConfigureAwait(false);
                return;
            }

            var resolvedDir = offer.UseActiveContextDirectory
                ? _directoryResolver.ResolveTargetDirectory(_getActiveMonitor(), offer.DropNormalizedX, offer.DropNormalizedY)
                : (!string.IsNullOrWhiteSpace(offer.Path) && Directory.Exists(offer.Path) ? offer.Path : _defaultSaveDirectory);

            var candidateFinalPath = Path.Combine(resolvedDir, safeFileName);
            bool willOverwrite = offer.OverwriteExisting && File.Exists(candidateFinalPath);

            var decision = await RequestApprovalWithTimeoutAsync(
                new FileTransferApprovalRequest(
                    offer.TransferId,
                    FileTransferDirection.Upload,
                    safeFileName,
                    offer.FileSizeBytes,
                    _remoteDeviceName,
                    _remoteUserName,
                    _remoteIpAddress,
                    TimeSpan.FromSeconds(30),
                    TargetDirectory: resolvedDir,
                    WillOverwriteExisting: willOverwrite),
                sessionToken).ConfigureAwait(false);

            if (!decision.Approved)
            {
                var reason = string.IsNullOrWhiteSpace(decision.Reason) ? "Pengiriman file ditolak oleh penerima Host." : decision.Reason;
                await SendDecisionAsync(offer.TransferId, false, reason, safeFileName, offer.FileSizeBytes, null, sessionToken).ConfigureAwait(false);
                _logger.LogInformation("Host rejected incoming file upload '{FileName}' from {Device}: {Reason}", safeFileName, _remoteDeviceName, reason);
                return;
            }

            try
            {
                var targetDir = !string.IsNullOrWhiteSpace(decision.SaveDirectoryOverride)
                    ? decision.SaveDirectoryOverride
                    : resolvedDir;

                Directory.CreateDirectory(targetDir);
                var finalPath = offer.OverwriteExisting
                    ? Path.Combine(targetDir, safeFileName)
                    : GetUniqueFilePath(targetDir, safeFileName);
                var partPath = finalPath + $".{Guid.NewGuid():N}.rdpart";

                var state = new IncomingUploadState(transferGuid, safeFileName, targetDir, finalPath, partPath, offer.FileSizeBytes);
                _uploads[transferGuid] = state;

                await SendDecisionAsync(offer.TransferId, true, "Disetujui oleh penerima Host.", safeFileName, offer.FileSizeBytes, targetDir, sessionToken).ConfigureAwait(false);
                _logger.LogInformation(
                    "Host approved incoming file upload '{FileName}' ({Bytes} bytes, Overwrite={Overwrite}) -> {Path}",
                    safeFileName, offer.FileSizeBytes, offer.OverwriteExisting, finalPath);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to initialize upload target for {FileName}", safeFileName);
                await SendDecisionAsync(offer.TransferId, false, $"Gagal menyiapkan folder tujuan: {ex.Message}", safeFileName, offer.FileSizeBytes, null, sessionToken).ConfigureAwait(false);
            }
        }, sessionToken);

        return Task.CompletedTask;
    }

    private Task HandleDownloadRequestAsync(FileControlMessage req, CancellationToken sessionToken)
    {
        _ = Task.Run(async () =>
        {
            if (!Guid.TryParse(req.TransferId, out var transferGuid))
            {
                return;
            }

            var requestedPath = req.Path?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(requestedPath) || !File.Exists(requestedPath))
            {
                await SendDecisionAsync(req.TransferId, false, "File tidak ditemukan di komputer Host.", null, 0, sessionToken).ConfigureAwait(false);
                return;
            }

            var fileInfo = new FileInfo(requestedPath);
            var decision = await RequestApprovalWithTimeoutAsync(
                new FileTransferApprovalRequest(
                    req.TransferId,
                    FileTransferDirection.Download,
                    fileInfo.Name,
                    fileInfo.Length,
                    _remoteDeviceName,
                    _remoteUserName,
                    _remoteIpAddress,
                    TimeSpan.FromSeconds(30)),
                sessionToken).ConfigureAwait(false);

            if (!decision.Approved)
            {
                var reason = string.IsNullOrWhiteSpace(decision.Reason) ? "Permintaan download file ditolak oleh Host." : decision.Reason;
                await SendDecisionAsync(req.TransferId, false, reason, fileInfo.Name, fileInfo.Length, sessionToken).ConfigureAwait(false);
                _logger.LogInformation("Host rejected file download '{File}' by {Device}: {Reason}", fileInfo.Name, _remoteDeviceName, reason);
                return;
            }

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
            _downloads[transferGuid] = linkedCts;

            try
            {
                await SendDecisionAsync(req.TransferId, true, "Download disetujui oleh Host.", fileInfo.Name, fileInfo.Length, linkedCts.Token).ConfigureAwait(false);

                using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using var fs = new FileStream(requestedPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileChunkSerializer.DefaultChunkSize, useAsync: true);

                var buffer = new byte[FileChunkSerializer.DefaultChunkSize];
                long offset = 0;

                while (true)
                {
                    int read = await fs.ReadAsync(buffer, linkedCts.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    sha256.AppendData(buffer, 0, read);
                    var chunkBytes = FileChunkSerializer.Serialize(transferGuid, offset, buffer.AsSpan(0, read));
                    await _frameStream.WriteFrameAsync(FrameType.FileChunk, chunkBytes, linkedCts.Token).ConfigureAwait(false);
                    offset += read;
                }

                var hashHex = Convert.ToHexString(sha256.GetHashAndReset());
                await SendControlAsync(new FileControlMessage
                {
                    Action = FileControlAction.TransferComplete,
                    TransferId = req.TransferId,
                    FileName = fileInfo.Name,
                    FileSizeBytes = offset,
                    Sha256Hex = hashHex
                }, linkedCts.Token).ConfigureAwait(false);

                _logger.LogInformation("Host completed file download '{File}' ({Bytes} bytes, SHA256={Hash}) to {Device}", fileInfo.Name, offset, hashHex[..12], _remoteDeviceName);
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("Host file download {TransferId} canceled.", req.TransferId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Host file download {TransferId} failed.", req.TransferId);
                await SendControlAsync(new FileControlMessage
                {
                    Action = FileControlAction.TransferCancel,
                    TransferId = req.TransferId,
                    Reason = $"Gagal mengirim file: {ex.Message}"
                }, sessionToken).ConfigureAwait(false);
            }
            finally
            {
                _downloads.TryRemove(transferGuid, out _);
            }
        }, sessionToken);

        return Task.CompletedTask;
    }

    private async Task HandleUploadCompleteAsync(FileControlMessage msg, CancellationToken sessionToken)
    {
        if (!Guid.TryParse(msg.TransferId, out var transferGuid) || !_uploads.TryRemove(transferGuid, out var upload))
        {
            return;
        }

        try
        {
            var actualHash = await upload.CompleteAndVerifyAsync(msg.Sha256Hex, sessionToken).ConfigureAwait(false);
            _directoryResolver.NotifyFilePlaced(upload.TargetDirectory, upload.FinalPath);
            _logger.LogInformation("Host received file '{FileName}' -> {Path} (SHA256={Hash})", upload.FileName, upload.FinalPath, actualHash[..12]);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Upload completion/verification failed for {TransferId}", msg.TransferId);
            upload.AbortAndDeletePartial();
            await SendControlAsync(new FileControlMessage
            {
                Action = FileControlAction.TransferCancel,
                TransferId = msg.TransferId,
                Reason = $"Verifikasi integritas file gagal: {ex.Message}"
            }, sessionToken).ConfigureAwait(false);
        }
        finally
        {
            await upload.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task HandleCancelAsync(FileControlMessage msg)
    {
        if (!Guid.TryParse(msg.TransferId, out var transferGuid))
        {
            return;
        }

        if (_downloads.TryRemove(transferGuid, out var cts))
        {
            try { await cts.CancelAsync().ConfigureAwait(false); } catch { }
        }

        if (_uploads.TryRemove(transferGuid, out var upload))
        {
            upload.AbortAndDeletePartial();
            await upload.DisposeAsync().ConfigureAwait(false);
            _logger.LogInformation("Incoming upload {TransferId} canceled: {Reason}", msg.TransferId, msg.Reason);
        }
    }

    private async Task AbortUploadAsync(Guid transferId, string reason, bool notifyPeer, CancellationToken ct)
    {
        if (_uploads.TryRemove(transferId, out var upload))
        {
            upload.AbortAndDeletePartial();
            await upload.DisposeAsync().ConfigureAwait(false);
        }

        if (notifyPeer)
        {
            await SendControlAsync(new FileControlMessage
            {
                Action = FileControlAction.TransferCancel,
                TransferId = transferId.ToString("N"),
                Reason = reason
            }, ct).ConfigureAwait(false);
        }
    }

    private async Task<FileTransferApprovalDecision> RequestApprovalWithTimeoutAsync(
        FileTransferApprovalRequest request,
        CancellationToken sessionToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
        timeoutCts.CancelAfter(request.Timeout);

        try
        {
            return await _approvalService.RequestApprovalAsync(request, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!sessionToken.IsCancellationRequested)
        {
            return new FileTransferApprovalDecision(false, "Persetujuan transfer file habis waktu (timeout).");
        }
    }

    private Task SendDecisionAsync(
        string transferId,
        bool accepted,
        string reason,
        string? fileName,
        long fileSize,
        string? resolvedTargetDirectory,
        CancellationToken ct)
    {
        return SendControlAsync(new FileControlMessage
        {
            Action = FileControlAction.TransferDecision,
            TransferId = transferId,
            Accepted = accepted,
            Reason = reason,
            FileName = fileName,
            FileSizeBytes = fileSize,
            ResolvedTargetDirectory = resolvedTargetDirectory
        }, ct);
    }

    private Task SendDecisionAsync(string transferId, bool accepted, string reason, string? fileName, long fileSize, CancellationToken ct) =>
        SendDecisionAsync(transferId, accepted, reason, fileName, fileSize, null, ct);

    private Task SendControlAsync(FileControlMessage message, CancellationToken ct)
    {
        var bytes = TransportPayloadSerializer.SerializeJson(message);
        return _frameStream.WriteFrameAsync(FrameType.FileControl, bytes, ct);
    }

    public static string SanitizeFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return string.Empty;
        }

        // Normalize both Windows and Unix separators so path traversal cannot sneak past
        var normalized = fileName.Replace('\\', '/');
        var lastSegment = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? string.Empty;
        var invalidChars = Path.GetInvalidFileNameChars();
        var cleaned = new string(lastSegment.Where(c => !invalidChars.Contains(c)).ToArray()).Trim();

        return cleaned is "." or ".." ? string.Empty : cleaned;
    }

    private static string GetUniqueFilePath(string directory, string fileName)
    {
        var candidate = Path.Combine(directory, fileName);
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (int i = 1; i < 10_000; i++)
        {
            candidate = Path.Combine(directory, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(directory, $"{stem}_{Guid.NewGuid():N}{ext}");
    }

    private static void TryAddShortcut(List<RemoteFileEntry> entries, string label, string path)
    {
        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
        {
            entries.Add(new RemoteFileEntry($"[Folder] {label}", path, true, 0, DateTimeOffset.UtcNow));
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var kvp in _downloads)
        {
            try { await kvp.Value.CancelAsync().ConfigureAwait(false); } catch { }
        }
        _downloads.Clear();

        foreach (var kvp in _uploads)
        {
            kvp.Value.AbortAndDeletePartial();
            await kvp.Value.DisposeAsync().ConfigureAwait(false);
        }
        _uploads.Clear();
    }

    private sealed class IncomingUploadState : IAsyncDisposable
    {
        private readonly FileStream _stream;
        private readonly IncrementalHash _sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private bool _completed;
        private bool _disposed;

        public IncomingUploadState(Guid transferId, string fileName, string targetDirectory, string finalPath, string partPath, long expectedSize)
        {
            TransferId = transferId;
            FileName = fileName;
            TargetDirectory = targetDirectory;
            FinalPath = finalPath;
            PartPath = partPath;
            ExpectedSize = expectedSize;
            _stream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, FileChunkSerializer.DefaultChunkSize, useAsync: true);
        }

        public Guid TransferId { get; }
        public string FileName { get; }
        public string TargetDirectory { get; }
        public string FinalPath { get; }
        public string PartPath { get; }
        public long ExpectedSize { get; }

        public async Task WriteChunkAsync(byte[] data, CancellationToken ct)
        {
            if (data.Length == 0) return;
            _sha256.AppendData(data);
            await _stream.WriteAsync(data, ct).ConfigureAwait(false);
        }

        public async Task<string> CompleteAndVerifyAsync(string? expectedSha256Hex, CancellationToken ct)
        {
            await _stream.FlushAsync(ct).ConfigureAwait(false);
            await _stream.DisposeAsync().ConfigureAwait(false);
            _disposed = true;

            var actualHash = Convert.ToHexString(_sha256.GetHashAndReset());
            if (!string.IsNullOrWhiteSpace(expectedSha256Hex)
                && !string.Equals(actualHash, expectedSha256Hex, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("SHA-256 checksum mismatch.");
            }

            File.Move(PartPath, FinalPath, overwrite: true);
            _completed = true;
            return actualHash;
        }

        public void AbortAndDeletePartial()
        {
            if (!_disposed)
            {
                try { _stream.Dispose(); } catch { }
                _disposed = true;
            }

            if (!_completed && File.Exists(PartPath))
            {
                try { File.Delete(PartPath); } catch { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (!_disposed)
            {
                await _stream.DisposeAsync().ConfigureAwait(false);
                _disposed = true;
            }

            _sha256.Dispose();
        }
    }
}
