using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Models;

namespace RemoteDesk.App.ViewModels;

public sealed partial class TransferItemViewModel : ObservableObject
{
    public TransferItemViewModel(FileTransferProgressInfo info)
    {
        TransferId = info.TransferId;
        SessionId = info.SessionId;
        FileName = info.FileName;
        Direction = info.Direction;
        Update(info);
    }

    public string TransferId { get; }
    public string SessionId { get; }
    public string FileName { get; }
    public FileTransferDirection Direction { get; }

    public string DirectionLabel => Direction == FileTransferDirection.Upload ? "Upload ↑" : "Download ↓";

    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _bytesDisplay = string.Empty;
    [ObservableProperty] private string _speedDisplay = "—";
    [ObservableProperty] private FileTransferState _state;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private bool _canCancel;

    public void Update(FileTransferProgressInfo info)
    {
        ProgressPercent = info.ProgressPercent;
        BytesDisplay = $"{FormatBytes(info.BytesTransferred)} / {FormatBytes(info.TotalBytes)}";
        SpeedDisplay = info.SpeedBytesPerSecond > 0 ? $"{FormatBytes((long)info.SpeedBytesPerSecond)}/s" : "—";
        State = info.State;
        StatusMessage = info.StatusMessage;
        CanCancel = info.State is FileTransferState.WaitingApproval or FileTransferState.InProgress;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):0.2} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):0.2} GB";
    }
}

public sealed class RemoteFileEntryViewModel
{
    public RemoteFileEntryViewModel(RemoteFileEntry model)
    {
        Model = model;
    }

    public RemoteFileEntry Model { get; }
    public string Name => Model.Name;
    public string FullPath => Model.FullPath;
    public bool IsDirectory => Model.IsDirectory;
    public bool IsFile => !Model.IsDirectory;
    public string TypeLabel => Model.IsDirectory ? "Folder" : "File";
    public string SizeDisplay => Model.IsDirectory ? "—" : TransferItemViewModel.FormatBytes(Model.SizeBytes);
    public string ModifiedDisplay => Model.LastModifiedUtc.ToLocalTime().ToString("dd MMM yyyy HH:mm");
}

public sealed partial class FileTransferViewModel : ObservableObject
{
    private readonly IViewerSessionManager _viewerSessionManager;
    private readonly Dictionary<string, TransferItemViewModel> _transferMap = new(StringComparer.Ordinal);

    public FileTransferViewModel(IViewerSessionManager viewerSessionManager)
    {
        _viewerSessionManager = viewerSessionManager;

        ActiveSessions = new ObservableCollection<ActiveSessionInfo>();
        RemoteEntries = new ObservableCollection<RemoteFileEntryViewModel>();
        Transfers = new ObservableCollection<TransferItemViewModel>();

        _viewerSessionManager.ActiveSessionsChanged += (_, _) => RunOnUiThread(RefreshSessions);
        _viewerSessionManager.FileTransferUpdated += (_, info) => RunOnUiThread(() => UpsertTransfer(info));

        RefreshSessions();
    }

    public ObservableCollection<ActiveSessionInfo> ActiveSessions { get; }
    public ObservableCollection<RemoteFileEntryViewModel> RemoteEntries { get; }
    public ObservableCollection<TransferItemViewModel> Transfers { get; }

    [ObservableProperty] private ActiveSessionInfo? _selectedSession;
    [ObservableProperty] private string _currentRemotePath = string.Empty;
    [ObservableProperty] private string? _parentRemotePath;
    [ObservableProperty] private string _feedbackMessage = string.Empty;
    [ObservableProperty] private bool _isFeedbackError;
    [ObservableProperty] private bool _hasActiveSession;
    [ObservableProperty] private bool _hasNoTransfers = true;

    partial void OnSelectedSessionChanged(ActiveSessionInfo? value)
    {
        HasActiveSession = value is not null;
        if (value is not null)
        {
            _ = LoadDirectoryAsync(string.Empty);
        }
        else
        {
            RemoteEntries.Clear();
            CurrentRemotePath = string.Empty;
            ParentRemotePath = null;
        }
    }

    public void RefreshSessions()
    {
        var currentSelectedId = SelectedSession?.SessionId;
        var sessions = _viewerSessionManager.ActiveSessions;

        // Avoid clearing ActiveSessions / re-triggering remote ListDirectory RPC on every 4-second heartbeat latency update
        bool membershipChanged = sessions.Count != ActiveSessions.Count
            || !sessions.Select(s => s.SessionId).SequenceEqual(ActiveSessions.Select(s => s.SessionId));

        if (membershipChanged)
        {
            ActiveSessions.Clear();
            foreach (var s in sessions)
            {
                ActiveSessions.Add(s);
            }

            SelectedSession = ActiveSessions.FirstOrDefault(s => s.SessionId == currentSelectedId)
                ?? ActiveSessions.FirstOrDefault();

            HasActiveSession = SelectedSession is not null;
        }

        foreach (var transfer in _viewerSessionManager.FileTransfers)
        {
            UpsertTransfer(transfer);
        }
    }

    [RelayCommand]
    private async Task LoadRootAsync() => await LoadDirectoryAsync(string.Empty);

    [RelayCommand]
    private async Task GoUpDirectoryAsync()
    {
        if (SelectedSession is null) return;
        await LoadDirectoryAsync(ParentRemotePath ?? string.Empty);
    }

    [RelayCommand]
    private async Task RefreshDirectoryAsync() => await LoadDirectoryAsync(CurrentRemotePath);

    [RelayCommand]
    private async Task OpenEntryAsync(RemoteFileEntryViewModel? entry)
    {
        if (entry is null || SelectedSession is null) return;

        if (entry.IsDirectory)
        {
            await LoadDirectoryAsync(entry.FullPath);
        }
        else
        {
            await DownloadEntryAsync(entry);
        }
    }

    [RelayCommand]
    private async Task UploadFileAsync()
    {
        if (SelectedSession is null)
        {
            SetFeedback("Pilih atau hubungkan sesi remote terlebih dahulu untuk mengirim file.", isError: true);
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Pilih File untuk Diunggah ke Komputer Host",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var sessionId = SelectedSession.SessionId;
        var remoteDir = string.IsNullOrWhiteSpace(CurrentRemotePath) ? null : CurrentRemotePath;
        var localPath = dialog.FileName;

        SetFeedback($"Mengirim penawaran upload '{System.IO.Path.GetFileName(localPath)}' ke Host...", isError: false);

        var result = await Task.Run(() => _viewerSessionManager.UploadFileAsync(sessionId, localPath, remoteDir));
        SetFeedback(result.Message, isError: !result.Succeeded);

        if (result.Succeeded && !string.IsNullOrWhiteSpace(CurrentRemotePath))
        {
            await LoadDirectoryAsync(CurrentRemotePath);
        }
    }

    [RelayCommand]
    private async Task DownloadEntryAsync(RemoteFileEntryViewModel? entry)
    {
        if (entry is null || entry.IsDirectory || SelectedSession is null)
        {
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "Simpan File dari Komputer Host",
            FileName = entry.Name,
            OverwritePrompt = true
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var sessionId = SelectedSession.SessionId;
        var remotePath = entry.FullPath;
        var localDest = dialog.FileName;

        SetFeedback($"Meminta persetujuan Host untuk mengunduh '{entry.Name}'...", isError: false);
        var result = await Task.Run(() => _viewerSessionManager.DownloadFileAsync(sessionId, remotePath, localDest));
        SetFeedback(result.Message, isError: !result.Succeeded);
    }

    [RelayCommand]
    private async Task CancelTransferAsync(TransferItemViewModel? item)
    {
        if (item is null) return;
        await _viewerSessionManager.CancelFileTransferAsync(item.SessionId, item.TransferId);
    }

    private async Task LoadDirectoryAsync(string path)
    {
        if (SelectedSession is null) return;

        var listing = await _viewerSessionManager.ListRemoteDirectoryAsync(SelectedSession.SessionId, path);
        CurrentRemotePath = listing.CurrentPath;
        ParentRemotePath = listing.ParentPath;

        RemoteEntries.Clear();
        foreach (var entry in listing.Entries)
        {
            RemoteEntries.Add(new RemoteFileEntryViewModel(entry));
        }

        if (!string.IsNullOrWhiteSpace(listing.ErrorMessage))
        {
            SetFeedback(listing.ErrorMessage, isError: true);
        }
    }

    private void UpsertTransfer(FileTransferProgressInfo info)
    {
        if (_transferMap.TryGetValue(info.TransferId, out var existing))
        {
            existing.Update(info);
        }
        else
        {
            var vm = new TransferItemViewModel(info);
            _transferMap[info.TransferId] = vm;
            Transfers.Insert(0, vm);
        }

        HasNoTransfers = Transfers.Count == 0;
    }

    private void SetFeedback(string message, bool isError)
    {
        FeedbackMessage = message;
        IsFeedbackError = isError;
    }

    private static void RunOnUiThread(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            action();
        else
            dispatcher.BeginInvoke(action);
    }
}
