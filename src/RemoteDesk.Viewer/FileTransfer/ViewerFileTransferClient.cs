using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using RemoteDesk.Core.Models;
using RemoteDesk.Network.Transport;

namespace RemoteDesk.Viewer.FileTransfer;

internal sealed class ViewerFileTransferClient : IAsyncDisposable
{
    private readonly string _sessionId;
    private readonly FrameStream _frameStream;
    private readonly Action<FileTransferProgressInfo> _onTransferUpdated;
    private readonly ILogger _logger;

    private readonly ConcurrentDictionary<string, TaskCompletionSource<FileControlMessage>> _pendingDirRequests = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<FileControlMessage>> _pendingDecisions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _activeUploadCancels = new();
    private readonly ConcurrentDictionary<Guid, ActiveDownloadState> _activeDownloads = new();
    private readonly ConcurrentDictionary<string, FileTransferProgressInfo> _transfers = new(StringComparer.Ordinal);

    public ViewerFileTransferClient(
        string sessionId,
        FrameStream frameStream,
        Action<FileTransferProgressInfo> onTransferUpdated,
        ILogger logger)
    {
        _sessionId = sessionId;
        _frameStream = frameStream;
        _onTransferUpdated = onTransferUpdated;
        _logger = logger;
    }

    public IReadOnlyList<FileTransferProgressInfo> Transfers => _transfers.Values.ToList();

    public async Task<RemoteDirectoryListing> ListDirectoryAsync(string? path, CancellationToken ct)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<FileControlMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingDirRequests[requestId] = tcs;

        try
        {
            await SendControlAsync(new FileControlMessage
            {
                Action = FileControlAction.ListDirectoryRequest,
                RequestId = requestId,
                Path = path ?? string.Empty
            }, ct).ConfigureAwait(false);

            var response = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            return new RemoteDirectoryListing(
                response.Path ?? string.Empty,
                response.ParentPath,
                response.Entries ?? new List<RemoteFileEntry>(),
                response.Accepted ? null : response.Reason);
        }
        catch (TimeoutException)
        {
            return new RemoteDirectoryListing(path ?? string.Empty, null, Array.Empty<RemoteFileEntry>(), "Timeout memuat daftar folder dari Host.");
        }
        finally
        {
            _pendingDirRequests.TryRemove(requestId, out _);
        }
    }

    public Task<FileTransferResult> UploadFileAsync(string localFilePath, string? remoteDirectory, CancellationToken ct) =>
        UploadFileAsync(localFilePath, new FileUploadOptions(ExplicitRemoteDirectory: remoteDirectory), ct);

    public async Task<FileTransferResult> UploadFileAsync(string localFilePath, FileUploadOptions options, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(localFilePath) || !File.Exists(localFilePath))
        {
            return new FileTransferResult(false, string.Empty, "File lokal tidak ditemukan.");
        }

        var fileInfo = new FileInfo(localFilePath);
        var transferGuid = Guid.NewGuid();
        var transferId = transferGuid.ToString("N");

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _activeUploadCancels[transferGuid] = linkedCts;

        var decisionTcs = new TaskCompletionSource<FileControlMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingDecisions[transferId] = decisionTcs;

        PublishProgress(transferId, fileInfo.Name, FileTransferDirection.Upload, 0, fileInfo.Length, 0, FileTransferState.WaitingApproval, "Menunggu persetujuan penerima di Host...");

        try
        {
            await SendControlAsync(new FileControlMessage
            {
                Action = FileControlAction.UploadOffer,
                TransferId = transferId,
                FileName = fileInfo.Name,
                FileSizeBytes = fileInfo.Length,
                Path = options.ExplicitRemoteDirectory,
                UseActiveContextDirectory = options.UseActiveContextDirectory,
                OverwriteExisting = options.OverwriteExisting,
                DropNormalizedX = options.DropNormalizedX,
                DropNormalizedY = options.DropNormalizedY
            }, linkedCts.Token).ConfigureAwait(false);

            var decision = await decisionTcs.Task.WaitAsync(TimeSpan.FromSeconds(35), linkedCts.Token).ConfigureAwait(false);
            if (!decision.Accepted)
            {
                var rejectReason = string.IsNullOrWhiteSpace(decision.Reason) ? "Upload ditolak oleh penerima." : decision.Reason;
                PublishProgress(transferId, fileInfo.Name, FileTransferDirection.Upload, 0, fileInfo.Length, 0, FileTransferState.Rejected, rejectReason);
                return new FileTransferResult(false, transferId, rejectReason);
            }

            var targetLabel = string.IsNullOrWhiteSpace(decision.ResolvedTargetDirectory)
                ? "Host"
                : decision.ResolvedTargetDirectory;

            PublishProgress(transferId, fileInfo.Name, FileTransferDirection.Upload, 0, fileInfo.Length, 0, FileTransferState.InProgress, $"Mengunggah ke {targetLabel}...");

            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var fs = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, FileChunkSerializer.DefaultChunkSize, useAsync: true);

            var buffer = new byte[FileChunkSerializer.DefaultChunkSize];
            long offset = 0;
            var sw = Stopwatch.StartNew();
            long lastReportMs = 0;

            while (true)
            {
                int read = await fs.ReadAsync(buffer, linkedCts.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                sha256.AppendData(buffer, 0, read);
                var chunkPayload = FileChunkSerializer.Serialize(transferGuid, offset, buffer.AsSpan(0, read));
                await _frameStream.WriteFrameAsync(FrameType.FileChunk, chunkPayload, linkedCts.Token).ConfigureAwait(false);
                offset += read;

                long nowMs = sw.ElapsedMilliseconds;
                if (nowMs - lastReportMs >= 80 || offset >= fileInfo.Length)
                {
                    lastReportMs = nowMs;
                    double speed = sw.Elapsed.TotalSeconds > 0.01 ? offset / sw.Elapsed.TotalSeconds : 0;
                    PublishProgress(transferId, fileInfo.Name, FileTransferDirection.Upload, offset, fileInfo.Length, speed, FileTransferState.InProgress, $"Mengunggah ke {targetLabel}...");
                }
            }

            var hashHex = Convert.ToHexString(sha256.GetHashAndReset());
            await SendControlAsync(new FileControlMessage
            {
                Action = FileControlAction.TransferComplete,
                TransferId = transferId,
                FileName = fileInfo.Name,
                FileSizeBytes = offset,
                Sha256Hex = hashHex
            }, linkedCts.Token).ConfigureAwait(false);

            double finalSpeed = sw.Elapsed.TotalSeconds > 0.01 ? offset / sw.Elapsed.TotalSeconds : offset;
            var doneMsg = options.OverwriteExisting
                ? $"Selesai (replace) di {targetLabel} • SHA-256 OK"
                : $"Upload selesai di {targetLabel} • SHA-256 OK";
            PublishProgress(transferId, fileInfo.Name, FileTransferDirection.Upload, offset, fileInfo.Length, finalSpeed, FileTransferState.Completed, doneMsg);
            return new FileTransferResult(true, transferId, $"File '{fileInfo.Name}' berhasil ditempatkan di {targetLabel}.", ResolvedRemoteDirectory: decision.ResolvedTargetDirectory);
        }
        catch (OperationCanceledException)
        {
            await TrySendCancelAsync(transferId, "Dibatalkan oleh pengirim.").ConfigureAwait(false);
            PublishProgress(transferId, fileInfo.Name, FileTransferDirection.Upload, 0, fileInfo.Length, 0, FileTransferState.Canceled, "Upload dibatalkan.");
            return new FileTransferResult(false, transferId, "Upload dibatalkan.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Upload transfer {TransferId} failed", transferId);
            await TrySendCancelAsync(transferId, ex.Message).ConfigureAwait(false);
            PublishProgress(transferId, fileInfo.Name, FileTransferDirection.Upload, 0, fileInfo.Length, 0, FileTransferState.Failed, $"Gagal: {ex.Message}");
            return new FileTransferResult(false, transferId, $"Upload gagal: {ex.Message}");
        }
        finally
        {
            _pendingDecisions.TryRemove(transferId, out _);
            _activeUploadCancels.TryRemove(transferGuid, out _);
        }
    }

    public async Task<FileTransferResult> DownloadFileAsync(string remoteFilePath, string localDestinationPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(remoteFilePath) || string.IsNullOrWhiteSpace(localDestinationPath))
        {
            return new FileTransferResult(false, string.Empty, "Path file remote atau tujuan lokal tidak valid.");
        }

        var transferGuid = Guid.NewGuid();
        var transferId = transferGuid.ToString("N");
        var displayFileName = Path.GetFileName(remoteFilePath);

        var decisionTcs = new TaskCompletionSource<FileControlMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingDecisions[transferId] = decisionTcs;

        var dir = Path.GetDirectoryName(localDestinationPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        // Register active download BEFORE sending DownloadRequest so early chunks arriving immediately after TransferDecision are never missed
        var downloadState = new ActiveDownloadState(transferGuid, transferId, displayFileName, localDestinationPath, totalBytes: 0);
        _activeDownloads[transferGuid] = downloadState;

        PublishProgress(transferId, displayFileName, FileTransferDirection.Download, 0, 0, 0, FileTransferState.WaitingApproval, "Menunggu persetujuan Host...");

        try
        {
            await SendControlAsync(new FileControlMessage
            {
                Action = FileControlAction.DownloadRequest,
                TransferId = transferId,
                Path = remoteFilePath
            }, ct).ConfigureAwait(false);

            var decision = await decisionTcs.Task.WaitAsync(TimeSpan.FromSeconds(35), ct).ConfigureAwait(false);
            if (!decision.Accepted)
            {
                var rejectReason = string.IsNullOrWhiteSpace(decision.Reason) ? "Download ditolak oleh Host." : decision.Reason;
                downloadState.FailAndDeletePartial(FileTransferState.Rejected, rejectReason);
                PublishProgress(transferId, displayFileName, FileTransferDirection.Download, 0, decision.FileSizeBytes, 0, FileTransferState.Rejected, rejectReason);
                return new FileTransferResult(false, transferId, rejectReason);
            }

            var resolvedName = string.IsNullOrWhiteSpace(decision.FileName) ? displayFileName : decision.FileName;
            downloadState.UpdateMetadata(resolvedName, decision.FileSizeBytes);

            PublishProgress(transferId, resolvedName, FileTransferDirection.Download, downloadState.BytesReceived, decision.FileSizeBytes, 0, FileTransferState.InProgress, "Mengunduh file terenkripsi...");

            using var reg = ct.Register(() => _ = CancelTransferAsync(transferId, CancellationToken.None));

            var result = await downloadState.CompletionTask.ConfigureAwait(false);
            return result;
        }
        catch (OperationCanceledException)
        {
            downloadState.FailAndDeletePartial(FileTransferState.Canceled, "Download dibatalkan.");
            await TrySendCancelAsync(transferId, "Download dibatalkan oleh penerima.").ConfigureAwait(false);
            PublishProgress(transferId, displayFileName, FileTransferDirection.Download, 0, 0, 0, FileTransferState.Canceled, "Download dibatalkan.");
            return new FileTransferResult(false, transferId, "Download dibatalkan.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Download transfer {TransferId} failed", transferId);
            downloadState.FailAndDeletePartial(FileTransferState.Failed, ex.Message);
            PublishProgress(transferId, displayFileName, FileTransferDirection.Download, 0, 0, 0, FileTransferState.Failed, $"Gagal: {ex.Message}");
            return new FileTransferResult(false, transferId, $"Download gagal: {ex.Message}");
        }
        finally
        {
            _pendingDecisions.TryRemove(transferId, out _);
            if (_activeDownloads.TryRemove(transferGuid, out var dl))
            {
                await dl.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public async Task CancelTransferAsync(string transferId, CancellationToken ct = default)
    {
        if (!Guid.TryParse(transferId, out var transferGuid))
        {
            return;
        }

        if (_pendingDecisions.TryRemove(transferId, out var pendingDecision))
        {
            pendingDecision.TrySetCanceled();
        }

        if (_activeUploadCancels.TryGetValue(transferGuid, out var uploadCts))
        {
            try { await uploadCts.CancelAsync().ConfigureAwait(false); } catch { }
        }

        if (_activeDownloads.TryRemove(transferGuid, out var download))
        {
            await TrySendCancelAsync(transferId, "Download dibatalkan oleh pengguna Viewer.").ConfigureAwait(false);
            download.FailAndDeletePartial(FileTransferState.Canceled, "Download dibatalkan.");
            PublishProgress(transferId, download.FileName, FileTransferDirection.Download, download.BytesReceived, download.TotalBytes, 0, FileTransferState.Canceled, "Download dibatalkan.");
            await download.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async Task HandleControlAsync(FileControlMessage msg)
    {
        switch (msg.Action)
        {
            case FileControlAction.ListDirectoryResponse:
                if (_pendingDirRequests.TryRemove(msg.RequestId, out var dirTcs))
                {
                    dirTcs.TrySetResult(msg);
                }
                break;

            case FileControlAction.TransferDecision:
                if (_pendingDecisions.TryRemove(msg.TransferId, out var decTcs))
                {
                    decTcs.TrySetResult(msg);
                }
                break;

            case FileControlAction.TransferComplete:
                if (Guid.TryParse(msg.TransferId, out var doneGuid) && _activeDownloads.TryRemove(doneGuid, out var dl))
                {
                    try
                    {
                        await dl.CompleteAndVerifyAsync(msg.Sha256Hex).ConfigureAwait(false);
                        double speed = dl.ElapsedSeconds > 0.01 ? dl.BytesReceived / dl.ElapsedSeconds : dl.BytesReceived;
                        PublishProgress(msg.TransferId, dl.FileName, FileTransferDirection.Download, dl.BytesReceived, dl.TotalBytes, speed, FileTransferState.Completed, "Download selesai & terverifikasi SHA-256.");
                        dl.MarkCompleted();
                    }
                    catch (Exception ex)
                    {
                        dl.FailAndDeletePartial(FileTransferState.Failed, $"Verifikasi integritas gagal: {ex.Message}");
                        PublishProgress(msg.TransferId, dl.FileName, FileTransferDirection.Download, dl.BytesReceived, dl.TotalBytes, 0, FileTransferState.Failed, $"Verifikasi gagal: {ex.Message}");
                    }
                    finally
                    {
                        await dl.DisposeAsync().ConfigureAwait(false);
                    }
                }
                break;

            case FileControlAction.TransferCancel:
                if (Guid.TryParse(msg.TransferId, out var cancelGuid))
                {
                    var reason = string.IsNullOrWhiteSpace(msg.Reason) ? "Transfer dibatalkan oleh Host." : msg.Reason;

                    if (_activeUploadCancels.TryGetValue(cancelGuid, out var upCts))
                    {
                        try { await upCts.CancelAsync().ConfigureAwait(false); } catch { }
                    }

                    if (_activeDownloads.TryRemove(cancelGuid, out var cancelDl))
                    {
                        cancelDl.FailAndDeletePartial(FileTransferState.Canceled, reason);
                        PublishProgress(msg.TransferId, cancelDl.FileName, FileTransferDirection.Download, cancelDl.BytesReceived, cancelDl.TotalBytes, 0, FileTransferState.Canceled, reason);
                        await cancelDl.DisposeAsync().ConfigureAwait(false);
                    }
                }
                break;
        }
    }

    public async Task HandleChunkAsync(FileChunkPacket chunk, CancellationToken ct)
    {
        if (!_activeDownloads.TryGetValue(chunk.TransferId, out var dl))
        {
            return;
        }

        try
        {
            await dl.WriteChunkAsync(chunk.Data, ct).ConfigureAwait(false);
            if (dl.ShouldReportProgress())
            {
                double speed = dl.ElapsedSeconds > 0.01 ? dl.BytesReceived / dl.ElapsedSeconds : 0;
                PublishProgress(dl.TransferId, dl.FileName, FileTransferDirection.Download, dl.BytesReceived, dl.TotalBytes, speed, FileTransferState.InProgress, "Mengunduh...");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error writing downloaded chunk for {TransferId}", dl.TransferId);
            await CancelTransferAsync(dl.TransferId, ct).ConfigureAwait(false);
        }
    }

    private void PublishProgress(
        string transferId,
        string fileName,
        FileTransferDirection direction,
        long bytesTransferred,
        long totalBytes,
        double speedBps,
        FileTransferState state,
        string message)
    {
        var info = new FileTransferProgressInfo(
            transferId,
            _sessionId,
            fileName,
            direction,
            bytesTransferred,
            totalBytes,
            speedBps,
            state,
            message);

        _transfers[transferId] = info;
        _onTransferUpdated(info);
    }

    private Task SendControlAsync(FileControlMessage message, CancellationToken ct)
    {
        var payload = TransportPayloadSerializer.SerializeJson(message);
        return _frameStream.WriteFrameAsync(FrameType.FileControl, payload, ct);
    }

    private async Task TrySendCancelAsync(string transferId, string reason)
    {
        try
        {
            await SendControlAsync(new FileControlMessage
            {
                Action = FileControlAction.TransferCancel,
                TransferId = transferId,
                Reason = reason
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Best effort
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var tcs in _pendingDirRequests.Values) tcs.TrySetCanceled();
        _pendingDirRequests.Clear();

        foreach (var tcs in _pendingDecisions.Values) tcs.TrySetCanceled();
        _pendingDecisions.Clear();

        foreach (var cts in _activeUploadCancels.Values)
        {
            try { await cts.CancelAsync().ConfigureAwait(false); } catch { }
        }
        _activeUploadCancels.Clear();

        foreach (var dl in _activeDownloads.Values)
        {
            dl.FailAndDeletePartial(FileTransferState.Failed, "Sesi remote terputus.");
            await dl.DisposeAsync().ConfigureAwait(false);
        }
        _activeDownloads.Clear();
    }

    private sealed class ActiveDownloadState : IAsyncDisposable
    {
        private readonly FileStream _stream;
        private readonly IncrementalHash _sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly TaskCompletionSource<FileTransferResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _lastReportMs;
        private bool _completed;
        private bool _streamDisposed;

        public ActiveDownloadState(Guid transferGuid, string transferId, string fileName, string finalPath, long totalBytes)
        {
            TransferGuid = transferGuid;
            TransferId = transferId;
            FileName = fileName;
            FinalPath = finalPath;
            PartPath = finalPath + ".rdpart";
            TotalBytes = totalBytes;
            _stream = new FileStream(PartPath, FileMode.Create, FileAccess.Write, FileShare.None, FileChunkSerializer.DefaultChunkSize, useAsync: true);
        }

        public Guid TransferGuid { get; }
        public string TransferId { get; }
        public string FileName { get; private set; }
        public string FinalPath { get; }
        public string PartPath { get; }
        public long TotalBytes { get; private set; }
        public long BytesReceived { get; private set; }
        public double ElapsedSeconds => _clock.Elapsed.TotalSeconds;
        public Task<FileTransferResult> CompletionTask => _completion.Task;

        public void UpdateMetadata(string fileName, long totalBytes)
        {
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                FileName = fileName;
            }

            if (totalBytes >= 0)
            {
                TotalBytes = totalBytes;
            }
        }

        public async Task WriteChunkAsync(byte[] data, CancellationToken ct)
        {
            if (data.Length == 0) return;
            _sha256.AppendData(data);
            await _stream.WriteAsync(data, ct).ConfigureAwait(false);
            BytesReceived += data.Length;
        }

        public bool ShouldReportProgress()
        {
            long now = _clock.ElapsedMilliseconds;
            if (now - _lastReportMs >= 80 || (TotalBytes > 0 && BytesReceived >= TotalBytes))
            {
                _lastReportMs = now;
                return true;
            }
            return false;
        }

        public async Task CompleteAndVerifyAsync(string? expectedSha256Hex)
        {
            await _stream.FlushAsync().ConfigureAwait(false);
            await _stream.DisposeAsync().ConfigureAwait(false);
            _streamDisposed = true;

            var actualHash = Convert.ToHexString(_sha256.GetHashAndReset());
            if (!string.IsNullOrWhiteSpace(expectedSha256Hex)
                && !string.Equals(actualHash, expectedSha256Hex, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("SHA-256 checksum mismatch.");
            }

            File.Move(PartPath, FinalPath, overwrite: true);
            _completed = true;
        }

        public void MarkCompleted()
        {
            _completion.TrySetResult(new FileTransferResult(true, TransferId, $"File '{FileName}' berhasil diunduh.", FinalPath));
        }

        public void FailAndDeletePartial(FileTransferState state, string reason)
        {
            if (!_streamDisposed)
            {
                try { _stream.Dispose(); } catch { }
                _streamDisposed = true;
            }

            if (!_completed && File.Exists(PartPath))
            {
                try { File.Delete(PartPath); } catch { }
            }

            _completion.TrySetResult(new FileTransferResult(false, TransferId, reason));
        }

        public async ValueTask DisposeAsync()
        {
            if (!_streamDisposed)
            {
                await _stream.DisposeAsync().ConfigureAwait(false);
                _streamDisposed = true;
            }

            _sha256.Dispose();
        }
    }
}
