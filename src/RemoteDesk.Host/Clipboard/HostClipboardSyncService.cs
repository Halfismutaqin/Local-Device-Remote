using Microsoft.Extensions.Logging;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Configuration;
using RemoteDesk.Network.Transport;

namespace RemoteDesk.Host.Clipboard;

/// <summary>
/// Permission-gated bidirectional text clipboard synchronizer for a Host session.
/// Only syncs when BOTH Host settings (EnableClipboardSync) AND Viewer opt-in are enabled.
/// </summary>
public sealed class HostClipboardSyncService : IAsyncDisposable
{
    private readonly RemoteDeskOptions _options;
    private readonly IClipboardProvider _clipboardProvider;
    private readonly FrameStream _frameStream;
    private readonly ILogger _logger;
    private readonly object _sync = new();

    private CancellationTokenSource? _cts;
    private Task? _watchTask;
    private bool _viewerOptIn;
    private uint _lastObservedSequence;
    private string? _lastSyncedText;
    private int _disposed;

    public HostClipboardSyncService(
        RemoteDeskOptions options,
        IClipboardProvider clipboardProvider,
        FrameStream frameStream,
        ILogger logger)
    {
        _options = options;
        _clipboardProvider = clipboardProvider;
        _frameStream = frameStream;
        _logger = logger;
    }

    public bool IsSyncActive => _options.EnableClipboardSync && Volatile.Read(ref _viewerOptIn);

    public async Task StartAsync(CancellationToken sessionToken)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
        _lastObservedSequence = _clipboardProvider.GetSequenceNumber();

        await SendPermissionStatusAsync(_cts.Token).ConfigureAwait(false);
        _watchTask = Task.Run(() => WatchHostClipboardLoopAsync(_cts.Token), _cts.Token);
    }

    public async Task HandleIncomingAsync(ClipboardSyncPayload payload, CancellationToken cancellationToken)
    {
        switch (payload.Type)
        {
            case ClipboardMessageType.ViewerOptInChanged:
                Volatile.Write(ref _viewerOptIn, payload.ViewerOptIn);
                _lastObservedSequence = _clipboardProvider.GetSequenceNumber();
                await SendPermissionStatusAsync(cancellationToken).ConfigureAwait(false);

                _logger.LogInformation(
                    "Clipboard sync opt-in updated by Viewer (ViewerOptIn={ViewerOptIn}, HostAllowed={HostAllowed})",
                    payload.ViewerOptIn,
                    _options.EnableClipboardSync);
                break;

            case ClipboardMessageType.TextUpdate:
                if (!IsSyncActive)
                {
                    _logger.LogDebug("Ignored incoming clipboard text because clipboard sync permission is disabled.");
                    await SendPermissionStatusAsync(cancellationToken).ConfigureAwait(false);
                    return;
                }

                var incomingText = payload.Text;
                if (string.IsNullOrEmpty(incomingText) || incomingText.Length > ClipboardSyncPayload.MaxTextLengthChars)
                {
                    return;
                }

                lock (_sync)
                {
                    if (string.Equals(_lastSyncedText, incomingText, StringComparison.Ordinal))
                    {
                        return;
                    }

                    _lastSyncedText = incomingText;
                }

                await _clipboardProvider.SetTextAsync(incomingText, cancellationToken).ConfigureAwait(false);
                _lastObservedSequence = _clipboardProvider.GetSequenceNumber();
                break;
        }
    }

    private async Task WatchHostClipboardLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(350));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (!IsSyncActive)
                {
                    _lastObservedSequence = _clipboardProvider.GetSequenceNumber();
                    continue;
                }

                uint currentSeq = _clipboardProvider.GetSequenceNumber();
                if (currentSeq == _lastObservedSequence)
                {
                    continue;
                }

                _lastObservedSequence = currentSeq;

                var text = await _clipboardProvider.GetTextAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(text) || text.Length > ClipboardSyncPayload.MaxTextLengthChars)
                {
                    continue;
                }

                bool shouldSend;
                lock (_sync)
                {
                    shouldSend = !string.Equals(_lastSyncedText, text, StringComparison.Ordinal);
                    if (shouldSend)
                    {
                        _lastSyncedText = text;
                    }
                }

                if (shouldSend)
                {
                    await SendPayloadAsync(new ClipboardSyncPayload
                    {
                        Type = ClipboardMessageType.TextUpdate,
                        SyncAllowedByHost = true,
                        ViewerOptIn = true,
                        Text = text
                    }, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal close
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Host clipboard watcher loop ended.");
        }
    }

    private Task SendPermissionStatusAsync(CancellationToken ct)
    {
        bool hostAllowed = _options.EnableClipboardSync;
        bool viewerOptIn = Volatile.Read(ref _viewerOptIn);

        string msg = !hostAllowed
            ? "Sinkronisasi clipboard dinonaktifkan oleh Host (aktifkan di Settings Host untuk mengizinkan)."
            : (viewerOptIn
                ? "Sinkronisasi clipboard teks dua arah aktif."
                : "Host mengizinkan clipboard sync. Aktifkan tombol Clipboard untuk mulai sinkronisasi.");

        return SendPayloadAsync(new ClipboardSyncPayload
        {
            Type = ClipboardMessageType.PermissionStatus,
            SyncAllowedByHost = hostAllowed,
            ViewerOptIn = viewerOptIn,
            StatusMessage = msg
        }, ct);
    }

    private Task SendPayloadAsync(ClipboardSyncPayload payload, CancellationToken ct)
    {
        var bytes = TransportPayloadSerializer.SerializeJson(payload);
        return _frameStream.WriteFrameAsync(FrameType.ClipboardText, bytes, ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_cts is not null)
        {
            try { await _cts.CancelAsync().ConfigureAwait(false); } catch { }
        }

        if (_watchTask is not null)
        {
            try { await _watchTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
        }

        _cts?.Dispose();
    }
}
