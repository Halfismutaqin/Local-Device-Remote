using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Models;

namespace RemoteDesk.App.Views;

public partial class RemoteSessionWindow : Window
{
    private sealed record QualityChoice(VideoQualityPreset Preset, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly IViewerSessionManager _viewerSessionManager;
    private readonly ActiveSessionInfo _session;
    private readonly QualityChoice[] _qualityChoices;
    private readonly Stopwatch _mouseMoveClock = Stopwatch.StartNew();

    // Non-blocking FIFO input queue so mouse/keyboard events never block WPF UI thread and preserve exact order
    private readonly Channel<RemoteInputEvent> _inputChannel = Channel.CreateBounded<RemoteInputEvent>(
        new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
    private readonly CancellationTokenSource _inputCts = new();

    private WriteableBitmap? _bitmap;
    private SessionVideoFrameEventArgs? _pendingFrame;
    private int _renderScheduled;
    private bool _suppressSelectionEvents;
    private bool _isInputControlEnabled = true;
    private bool _isClipboardSyncEnabled;
    private bool _hostAllowsClipboardSync;
    private uint _lastLocalClipboardSeq;
    private string? _lastSyncedClipboardText;
    private readonly DispatcherTimer _clipboardWatchTimer;
    private long _lastMouseMoveMs = -100;
    private bool _isFullscreen;
    private WindowStyle _restoreStyle;
    private WindowState _restoreState;
    private ResizeMode _restoreResizeMode;
    private bool _isClosingFromRemote;
    private bool _isClosed;

    public RemoteSessionWindow(IViewerSessionManager viewerSessionManager, ActiveSessionInfo session)
    {
        InitializeComponent();

        _viewerSessionManager = viewerSessionManager;
        _session = session;

        Title = $"LDR (Local Device Remote) — {session.RemoteDeviceName} ({session.RemoteIpAddress}) [{session.SecurityProtocol}]";
        SessionTitleText.Text = $"{session.RemoteDeviceName}  ({session.RemoteIpAddress}:{session.RemotePort})";
        SecurityBadgeText.Text = $"{session.SecurityProtocol} • {session.AuthMethod}";

        _qualityChoices =
        [
            new(VideoQualityPreset.Low, VideoQualityProfiles.GetProfile(VideoQualityPreset.Low).Label),
            new(VideoQualityPreset.Balanced, VideoQualityProfiles.GetProfile(VideoQualityPreset.Balanced).Label),
            new(VideoQualityPreset.High, VideoQualityProfiles.GetProfile(VideoQualityPreset.High).Label),
            new(VideoQualityPreset.Ultra, VideoQualityProfiles.GetProfile(VideoQualityPreset.Ultra).Label)
        ];

        _suppressSelectionEvents = true;
        QualityComboBox.ItemsSource = _qualityChoices;
        QualityComboBox.SelectedIndex = 1; // Balanced
        _suppressSelectionEvents = false;

        var existingMonitors = _viewerSessionManager.GetSessionMonitors(_session.SessionId);
        if (existingMonitors.Count > 0)
        {
            PopulateMonitors(existingMonitors, 0);
        }

        _viewerSessionManager.VideoFrameReceived += OnVideoFrameReceived;
        _viewerSessionManager.MonitorListReceived += OnMonitorListReceived;
        _viewerSessionManager.SessionDisconnected += OnSessionDisconnected;
        _viewerSessionManager.FileTransferUpdated += OnFileTransferUpdated;
        _viewerSessionManager.ClipboardUpdated += OnClipboardUpdated;

        _lastLocalClipboardSeq = GetClipboardSequenceNumber();
        _clipboardWatchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _clipboardWatchTimer.Tick += ClipboardWatchTimer_Tick;
        _clipboardWatchTimer.Start();

        _ = Task.Run(() => InputSenderLoopAsync(_inputCts.Token));
        Closed += OnWindowClosed;
    }

    public string SessionId => _session.SessionId;

    private async Task InputSenderLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var ev in _inputChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await _viewerSessionManager.SendInputEventAsync(_session.SessionId, ev, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal close
        }
        catch
        {
            // Session closed
        }
    }

    private void EnqueueInput(in RemoteInputEvent ev)
    {
        _inputChannel.Writer.TryWrite(ev);
    }

    private bool TryGetNormalizedPointer(MouseEventArgs e, out float normX, out float normY)
    {
        double width = RemoteScreenImage.ActualWidth;
        double height = RemoteScreenImage.ActualHeight;
        if (width <= 1.0 || height <= 1.0)
        {
            normX = 0;
            normY = 0;
            return false;
        }

        var pos = e.GetPosition(RemoteScreenImage);
        normX = (float)Math.Clamp(pos.X / width, 0.0, 1.0);
        normY = (float)Math.Clamp(pos.Y / height, 0.0, 1.0);
        return true;
    }

    private void RemoteScreenImage_MouseEnter(object sender, MouseEventArgs e)
    {
        if (!_isInputControlEnabled)
        {
            RemoteCursorMarker.Visibility = Visibility.Collapsed;
            return;
        }

        UpdateRemoteCursorOverlay(e);
        if (TryGetNormalizedPointer(e, out float nx, out float ny))
        {
            // Immediately sync Host cursor to Viewer pointer position on first hover (AnyDesk behavior)
            EnqueueInput(new RemoteInputEvent(RemoteInputEventType.MouseMove, nx, ny));
        }
    }

    private void RemoteScreenImage_MouseLeave(object sender, MouseEventArgs e)
    {
        RemoteCursorMarker.Visibility = Visibility.Collapsed;
    }

    private void UpdateRemoteCursorOverlay(MouseEventArgs e, bool isPressed = false)
    {
        if (!_isInputControlEnabled || RemoteScreenImage.ActualWidth <= 1.0 || RemoteScreenImage.ActualHeight <= 1.0)
        {
            RemoteCursorMarker.Visibility = Visibility.Collapsed;
            return;
        }

        var pt = e.GetPosition(VideoViewport);
        Canvas.SetLeft(RemoteCursorMarker, pt.X - 11);
        Canvas.SetTop(RemoteCursorMarker, pt.Y - 11);
        RemoteCursorHalo.Stroke = isPressed ? Brushes.LimeGreen : (Brush)FindResource("AccentSkyBrush");
        RemoteCursorMarker.Visibility = Visibility.Visible;
    }

    private void RemoteScreenImage_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isInputControlEnabled)
        {
            RemoteCursorMarker.Visibility = Visibility.Collapsed;
            return;
        }

        UpdateRemoteCursorOverlay(e, e.LeftButton == MouseButtonState.Pressed || e.RightButton == MouseButtonState.Pressed);

        long now = _mouseMoveClock.ElapsedMilliseconds;
        if (now - _lastMouseMoveMs < 8) // Cap ~125 Hz for smooth, efficient LAN input
        {
            return;
        }

        if (!TryGetNormalizedPointer(e, out float nx, out float ny))
        {
            return;
        }

        _lastMouseMoveMs = now;
        EnqueueInput(new RemoteInputEvent(RemoteInputEventType.MouseMove, nx, ny));
    }

    private void RemoteScreenImage_MouseDown(object sender, MouseButtonEventArgs e)
    {
        VideoViewport.Focus();
        if (!_isInputControlEnabled)
        {
            return;
        }

        UpdateRemoteCursorOverlay(e, isPressed: true);

        var btn = MapMouseButton(e.ChangedButton);
        if (btn == RemoteMouseButton.None || !TryGetNormalizedPointer(e, out float nx, out float ny))
        {
            return;
        }

        EnqueueInput(new RemoteInputEvent(RemoteInputEventType.MouseDown, nx, ny, btn));
        e.Handled = true;
    }

    private void RemoteScreenImage_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isInputControlEnabled)
        {
            return;
        }

        UpdateRemoteCursorOverlay(e, isPressed: false);

        var btn = MapMouseButton(e.ChangedButton);
        if (btn == RemoteMouseButton.None || !TryGetNormalizedPointer(e, out float nx, out float ny))
        {
            return;
        }

        EnqueueInput(new RemoteInputEvent(RemoteInputEventType.MouseUp, nx, ny, btn));
        e.Handled = true;
    }

    private void RemoteScreenImage_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_isInputControlEnabled || !TryGetNormalizedPointer(e, out float nx, out float ny))
        {
            return;
        }

        EnqueueInput(new RemoteInputEvent(RemoteInputEventType.MouseWheel, nx, ny, WheelDelta: e.Delta));
        e.Handled = true;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        // Local fullscreen toggle shortcut: F11 (or Ctrl+Alt+F)
        if (key == Key.F11 || (key == Key.F && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Alt)))
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }

        // Quick Multi-Monitor cycle shortcuts: Ctrl+Alt+Right / Ctrl+Alt+Left
        if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Alt) && (key == Key.Right || key == Key.Left))
        {
            CycleMonitor(step: key == Key.Right ? 1 : -1);
            e.Handled = true;
            return;
        }

        if (!_isInputControlEnabled)
        {
            if (key == Key.Escape && _isFullscreen)
            {
                ToggleFullscreen();
                e.Handled = true;
            }
            return;
        }

        // Do not hijack keyboard when user is interacting with toolbar dropdowns
        if (MonitorComboBox.IsDropDownOpen || QualityComboBox.IsDropDownOpen)
        {
            return;
        }

        // Context-aware Ctrl+V file paste: if local Viewer clipboard contains copied file(s),
        // upload & replace them directly into the active Desktop / File Explorer folder on Host!
        if (key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && TryGetClipboardFiles(out var clipboardFiles))
        {
            e.Handled = true;
            _ = UploadContextFilesAsync(clipboardFiles, dropNormX: null, dropNormY: null);
            return;
        }

        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk is <= 0 or > 0xFF)
        {
            return;
        }

        ushort scanCode = (ushort)MapVirtualKey((uint)vk, 0);
        bool isExtended = IsExtendedKey(key);

        EnqueueInput(new RemoteInputEvent(
            RemoteInputEventType.KeyDown,
            VirtualKey: (ushort)vk,
            ScanCode: scanCode,
            IsExtendedKey: isExtended));

        e.Handled = true;
    }

    private void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (!_isInputControlEnabled || MonitorComboBox.IsDropDownOpen || QualityComboBox.IsDropDownOpen)
        {
            return;
        }

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.F11)
        {
            return;
        }

        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk is <= 0 or > 0xFF)
        {
            return;
        }

        ushort scanCode = (ushort)MapVirtualKey((uint)vk, 0);
        bool isExtended = IsExtendedKey(key);

        EnqueueInput(new RemoteInputEvent(
            RemoteInputEventType.KeyUp,
            VirtualKey: (ushort)vk,
            ScanCode: scanCode,
            IsExtendedKey: isExtended));

        e.Handled = true;
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        // Prevent stuck modifier keys on Host when Viewer loses focus (e.g. Alt+Tab)
        if (_isInputControlEnabled)
        {
            EnqueueInput(new RemoteInputEvent(RemoteInputEventType.ReleaseAll));
        }
    }

    private void VideoViewport_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            DropFileOverlay.Visibility = Visibility.Visible;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }

        e.Handled = true;
    }

    private void VideoViewport_PreviewDragLeave(object sender, DragEventArgs e)
    {
        DropFileOverlay.Visibility = Visibility.Collapsed;
    }

    private void VideoViewport_PreviewDrop(object sender, DragEventArgs e)
    {
        DropFileOverlay.Visibility = Visibility.Collapsed;

        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            return;
        }

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] droppedPaths || droppedPaths.Length == 0)
        {
            return;
        }

        float? dropNormX = null;
        float? dropNormY = null;
        if (RemoteScreenImage.ActualWidth > 1.0 && RemoteScreenImage.ActualHeight > 1.0)
        {
            var pt = e.GetPosition(RemoteScreenImage);
            dropNormX = (float)Math.Clamp(pt.X / RemoteScreenImage.ActualWidth, 0.0, 1.0);
            dropNormY = (float)Math.Clamp(pt.Y / RemoteScreenImage.ActualHeight, 0.0, 1.0);
        }

        var filesOnly = droppedPaths.Where(System.IO.File.Exists).ToArray();
        if (filesOnly.Length == 0)
        {
            ShowTransferToast("Drag & Drop File", 0, "Saat ini hanya file (bukan folder kosong) yang dapat di-drop langsung.");
            return;
        }

        e.Handled = true;
        _ = UploadContextFilesAsync(filesOnly, dropNormX, dropNormY);
    }

    private static bool TryGetClipboardFiles(out string[] files)
    {
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                var list = Clipboard.GetFileDropList();
                var result = list.Cast<string>().Where(System.IO.File.Exists).ToArray();
                if (result.Length > 0)
                {
                    files = result;
                    return true;
                }
            }
        }
        catch
        {
            // Clipboard temporarily locked by another app
        }

        files = Array.Empty<string>();
        return false;
    }

    private async Task UploadContextFilesAsync(string[] filePaths, float? dropNormX, float? dropNormY)
    {
        var uploadOptions = new FileUploadOptions(
            UseActiveContextDirectory: true,
            OverwriteExisting: true,
            DropNormalizedX: dropNormX,
            DropNormalizedY: dropNormY);

        for (int i = 0; i < filePaths.Length; i++)
        {
            var path = filePaths[i];
            var fileName = System.IO.Path.GetFileName(path);
            ShowTransferToast(
                filePaths.Length > 1 ? $"Mengirim ({i + 1}/{filePaths.Length}): {fileName}" : $"Mengirim: {fileName}",
                0,
                "Mendeteksi folder aktif (Desktop / File Explorer) & menunggu persetujuan Host...");

            var result = await Task.Run(() => _viewerSessionManager.UploadFileAsync(_session.SessionId, path, uploadOptions));
            ShowTransferToast(
                result.Succeeded ? $"Terkirim: {fileName}" : $"Gagal: {fileName}",
                result.Succeeded ? 100 : 0,
                result.Message);
        }
    }

    private void OnFileTransferUpdated(object? sender, FileTransferProgressInfo info)
    {
        if (!string.Equals(info.SessionId, _session.SessionId, StringComparison.Ordinal))
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            var verb = info.Direction == FileTransferDirection.Upload ? "Upload" : "Download";
            ShowTransferToast($"{verb}: {info.FileName} ({info.ProgressPercent:0}%)", info.ProgressPercent, info.StatusMessage);
        });
    }

    private void ShowTransferToast(string title, double progress, string status)
    {
        TransferToastTitle.Text = title;
        TransferToastProgress.Value = Math.Clamp(progress, 0, 100);
        TransferToastStatus.Text = status;
        TransferToastBanner.Visibility = Visibility.Visible;
    }

    private void CloseTransferToast_Click(object sender, RoutedEventArgs e)
    {
        TransferToastBanner.Visibility = Visibility.Collapsed;
    }

    private async void ClipboardSyncToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_isClipboardSyncEnabled && !_hostAllowsClipboardSync)
        {
            ShowTransferToast(
                "Izin Clipboard Sync Diperlukan",
                0,
                "Komputer Host belum mengaktifkan sinkronisasi clipboard. Aktifkan 'Izinkan sinkronisasi clipboard teks' di menu Settings Host.");
            return;
        }

        _isClipboardSyncEnabled = !_isClipboardSyncEnabled;
        ClipboardSyncToggleButton.Content = _isClipboardSyncEnabled ? "Clipboard: Aktif" : "Clipboard: Mati";
        _lastLocalClipboardSeq = GetClipboardSequenceNumber();

        try
        {
            await _viewerSessionManager.SetClipboardSyncEnabledAsync(_session.SessionId, _isClipboardSyncEnabled);
            ShowTransferToast(
                "Clipboard Sync",
                _isClipboardSyncEnabled ? 100 : 0,
                _isClipboardSyncEnabled
                    ? "Sinkronisasi clipboard teks dua arah aktif."
                    : "Sinkronisasi clipboard teks dinonaktifkan.");
        }
        catch
        {
            // Ignore if closing
        }

        VideoViewport.Focus();
    }

    private void OnClipboardUpdated(object? sender, SessionClipboardEventArgs e)
    {
        if (!string.Equals(e.SessionId, _session.SessionId, StringComparison.Ordinal))
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            _hostAllowsClipboardSync = e.HostAllowsClipboardSync;
            if (!_hostAllowsClipboardSync && _isClipboardSyncEnabled)
            {
                _isClipboardSyncEnabled = false;
                ClipboardSyncToggleButton.Content = "Clipboard: Mati";
            }

            if (e.IsTextUpdate && _isClipboardSyncEnabled && !string.IsNullOrEmpty(e.Text))
            {
                if (!string.Equals(_lastSyncedClipboardText, e.Text, StringComparison.Ordinal))
                {
                    _lastSyncedClipboardText = e.Text;
                    try
                    {
                        Clipboard.SetText(e.Text);
                        _lastLocalClipboardSeq = GetClipboardSequenceNumber();
                    }
                    catch
                    {
                        // Clipboard briefly locked by another app
                    }
                }
            }
        });
    }

    private async void ClipboardWatchTimer_Tick(object? sender, EventArgs e)
    {
        if (!_isClipboardSyncEnabled || !_hostAllowsClipboardSync)
        {
            return;
        }

        uint currentSeq = GetClipboardSequenceNumber();
        if (currentSeq == _lastLocalClipboardSeq)
        {
            return;
        }

        _lastLocalClipboardSeq = currentSeq;

        try
        {
            // Do not read text if clipboard holds files (handled by Ctrl+V file transfer)
            if (Clipboard.ContainsFileDropList() || !Clipboard.ContainsText())
            {
                return;
            }

            var text = Clipboard.GetText();
            if (string.IsNullOrEmpty(text) || string.Equals(_lastSyncedClipboardText, text, StringComparison.Ordinal))
            {
                return;
            }

            _lastSyncedClipboardText = text;
            await _viewerSessionManager.SendClipboardTextAsync(_session.SessionId, text);
        }
        catch
        {
            // Ignore transient clipboard lock
        }
    }

    private async void RefreshMonitorsButton_Click(object sender, RoutedEventArgs e)
    {
        await PushStreamConfigAsync(requestKeyFrame: false, requestMonitorRefresh: true);
        VideoViewport.Focus();
    }

    private void CycleMonitor(int step)
    {
        if (MonitorComboBox.Items.Count <= 1)
        {
            return;
        }

        int count = MonitorComboBox.Items.Count;
        int nextIndex = (MonitorComboBox.SelectedIndex + step + count) % count;
        MonitorComboBox.SelectedIndex = nextIndex;
    }

    private void InputControlToggleButton_Click(object sender, RoutedEventArgs e)
    {
        _isInputControlEnabled = !_isInputControlEnabled;
        InputControlToggleButton.Content = _isInputControlEnabled ? "Kontrol: Aktif" : "Hanya Lihat";

        if (!_isInputControlEnabled)
        {
            EnqueueInput(new RemoteInputEvent(RemoteInputEventType.ReleaseAll));
        }
        else
        {
            VideoViewport.Focus();
        }
    }

    private static RemoteMouseButton MapMouseButton(MouseButton button) => button switch
    {
        MouseButton.Left => RemoteMouseButton.Left,
        MouseButton.Right => RemoteMouseButton.Right,
        MouseButton.Middle => RemoteMouseButton.Middle,
        MouseButton.XButton1 => RemoteMouseButton.XButton1,
        MouseButton.XButton2 => RemoteMouseButton.XButton2,
        _ => RemoteMouseButton.None
    };

    private static bool IsExtendedKey(Key key) => key is
        Key.RightAlt or Key.RightCtrl or Key.LWin or Key.RWin or Key.Apps or
        Key.Insert or Key.Delete or Key.Home or Key.End or Key.PageUp or Key.PageDown or
        Key.Up or Key.Down or Key.Left or Key.Right or Key.Divide or Key.NumLock or Key.PrintScreen;

    private void OnVideoFrameReceived(object? sender, SessionVideoFrameEventArgs e)
    {
        if (_isClosed || !string.Equals(e.SessionId, _session.SessionId, StringComparison.Ordinal))
        {
            return;
        }

        Interlocked.Exchange(ref _pendingFrame, e);
        if (Interlocked.Exchange(ref _renderScheduled, 1) == 0)
        {
            // Use Background priority so mouse/keyboard/window controls are NEVER starved by video rendering
            Dispatcher.BeginInvoke(DispatcherPriority.Background, RenderPendingFrame);
        }
    }

    private unsafe void RenderPendingFrame()
    {
        Interlocked.Exchange(ref _renderScheduled, 0);
        if (_isClosed || !IsLoaded)
        {
            Interlocked.Exchange(ref _pendingFrame, null);
            return;
        }

        var args = Interlocked.Exchange(ref _pendingFrame, null);
        if (args is null)
        {
            return;
        }

        var frame = args.Frame;
        if (frame.Width <= 0 || frame.Height <= 0 || frame.Stride < frame.Width * 4 || frame.BgraPixels is null)
        {
            return;
        }

        long requiredSrcBytes = (long)frame.Stride * frame.Height;
        if (frame.BgraPixels.Length < requiredSrcBytes)
        {
            return;
        }

        try
        {
            if (_bitmap is null || _bitmap.PixelWidth != frame.Width || _bitmap.PixelHeight != frame.Height)
            {
                _bitmap = new WriteableBitmap(frame.Width, frame.Height, 96, 96, PixelFormats.Bgra32, null);
                RemoteScreenImage.Source = _bitmap;
            }

            _bitmap.Lock();
            try
            {
                int dstStride = _bitmap.BackBufferStride;
                int copyBytesPerRow = Math.Min(dstStride, frame.Stride);
                long dstTotalBytes = (long)dstStride * _bitmap.PixelHeight;
                byte* dstBase = (byte*)_bitmap.BackBuffer;

                fixed (byte* srcBase = frame.BgraPixels)
                {
                    if (dstStride == frame.Stride && requiredSrcBytes <= dstTotalBytes)
                    {
                        Buffer.MemoryCopy(srcBase, dstBase, dstTotalBytes, requiredSrcBytes);
                    }
                    else
                    {
                        int rows = Math.Min(frame.Height, _bitmap.PixelHeight);
                        for (int row = 0; row < rows; row++)
                        {
                            Buffer.MemoryCopy(
                                srcBase + ((long)row * frame.Stride),
                                dstBase + ((long)row * dstStride),
                                dstStride,
                                copyBytesPerRow);
                        }
                    }
                }

                _bitmap.AddDirtyRect(new Int32Rect(0, 0, frame.Width, frame.Height));
            }
            finally
            {
                _bitmap.Unlock();
            }

            if (WaitingOverlay.Visibility != Visibility.Collapsed)
            {
                WaitingOverlay.Visibility = Visibility.Collapsed;
            }

            var stats = args.Stats;
            StatsText.Text = $"{stats.Width}×{stats.Height}  •  {stats.Fps:0.0} FPS  •  {stats.BitrateKbps:0} kbps  •  {stats.CodecName}  •  {stats.CaptureBackend}";
        }
        catch
        {
            // Protect UI thread from transient D3D/WPF surface loss during display switches or window teardown
        }
    }

    private void OnMonitorListReceived(object? sender, SessionMonitorsEventArgs e)
    {
        if (!string.Equals(e.SessionId, _session.SessionId, StringComparison.Ordinal))
        {
            return;
        }

        Dispatcher.BeginInvoke(() => PopulateMonitors(e.Monitors, e.ActiveMonitorIndex));
    }

    private void PopulateMonitors(IReadOnlyList<MonitorInfo> monitors, int activeIndex)
    {
        _suppressSelectionEvents = true;
        MonitorComboBox.ItemsSource = monitors;
        MonitorComboBox.SelectedIndex = activeIndex >= 0 && activeIndex < monitors.Count ? activeIndex : 0;
        _suppressSelectionEvents = false;
    }

    private void OnSessionDisconnected(object? sender, SessionDisconnectedEventArgs e)
    {
        if (_isClosed || !string.Equals(e.SessionId, _session.SessionId, StringComparison.Ordinal))
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (_isClosed)
            {
                return;
            }

            _isClosingFromRemote = true;
            OverlayStatusText.Text = $"Sesi berakhir: {e.Reason}";
            WaitingOverlay.Visibility = Visibility.Visible;
            try
            {
                Close();
            }
            catch
            {
                // Window already closing
            }
        });
    }

    private async void MonitorComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionEvents)
        {
            return;
        }

        await PushStreamConfigAsync(requestKeyFrame: true);
        VideoViewport.Focus();
    }

    private async void QualityComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionEvents)
        {
            return;
        }

        await PushStreamConfigAsync(requestKeyFrame: true);
        VideoViewport.Focus();
    }

    private async Task PushStreamConfigAsync(bool requestKeyFrame, bool requestMonitorRefresh = false)
    {
        var quality = (QualityComboBox.SelectedItem as QualityChoice)?.Preset ?? VideoQualityPreset.Balanced;
        var monitorIdx = (MonitorComboBox.SelectedItem as MonitorInfo)?.Index ?? 0;

        try
        {
            await _viewerSessionManager.UpdateStreamConfigAsync(_session.SessionId, quality, monitorIdx, requestKeyFrame, requestMonitorRefresh);
        }
        catch
        {
            // Session may already be closing
        }
    }

    private void FullscreenButton_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ToggleFullscreen()
    {
        if (!_isFullscreen)
        {
            _restoreStyle = WindowStyle;
            _restoreState = WindowState;
            _restoreResizeMode = ResizeMode;

            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            _isFullscreen = true;
            FullscreenButton.Content = "Keluar Fullscreen (F11)";
        }
        else
        {
            WindowStyle = _restoreStyle;
            ResizeMode = _restoreResizeMode;
            WindowState = _restoreState;
            _isFullscreen = false;
            FullscreenButton.Content = "Fullscreen (F11)";
        }

        VideoViewport.Focus();
    }

    private async void DisconnectButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewerSessionManager.DisconnectAsync(_session.SessionId);
        }
        catch
        {
            // Best effort
        }

        try
        {
            Close();
        }
        catch
        {
            // Already closing
        }
    }

    private async void OnWindowClosed(object? sender, EventArgs e)
    {
        _isClosed = true;
        Interlocked.Exchange(ref _pendingFrame, null);

        try
        {
            _clipboardWatchTimer.Stop();
            _viewerSessionManager.VideoFrameReceived -= OnVideoFrameReceived;
            _viewerSessionManager.MonitorListReceived -= OnMonitorListReceived;
            _viewerSessionManager.SessionDisconnected -= OnSessionDisconnected;
            _viewerSessionManager.FileTransferUpdated -= OnFileTransferUpdated;
            _viewerSessionManager.ClipboardUpdated -= OnClipboardUpdated;

            _inputChannel.Writer.TryComplete();
            await _inputCts.CancelAsync();
            _inputCts.Dispose();

            if (!_isClosingFromRemote)
            {
                await _viewerSessionManager.DisconnectAsync(_session.SessionId);
            }
        }
        catch
        {
            // Never allow unhandled exception to escape async void Closed handler
        }
    }

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();
}
