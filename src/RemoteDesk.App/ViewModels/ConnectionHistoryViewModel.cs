using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Configuration;
using RemoteDesk.Core.Export;
using RemoteDesk.Core.Models;

namespace RemoteDesk.App.ViewModels;

public sealed class ConnectionRecordRowViewModel
{
    public ConnectionRecordRowViewModel(ConnectionRecord model)
    {
        Model = model;
    }

    public ConnectionRecord Model { get; }
    public string RemoteDeviceName => Model.RemoteDeviceName;
    public string RemoteIpAddress => Model.RemoteIpAddress;
    public string LocalUser => Model.LocalUser;
    public string DirectionLabel => Model.Direction == SessionDirection.OutgoingViewer ? "Outgoing (Viewer)" : "Incoming (Host)";
    public string StartedLocalDisplay => Model.StartedAtUtc.ToLocalTime().ToString("dd MMM yyyy HH:mm:ss");
    public string DurationDisplay => Model.Duration.ToString(@"hh\:mm\:ss");
    public string StatusLabel => Model.Status.ToString();
    public string Notes => Model.Notes;
}

public sealed class ActivityLogRowViewModel
{
    public ActivityLogRowViewModel(ActivityLogEntry entry)
    {
        Entry = entry;
    }

    public ActivityLogEntry Entry { get; }
    public string TimestampLocalDisplay => Entry.TimestampUtc.ToLocalTime().ToString("dd MMM HH:mm:ss");
    public string CategoryLabel => Entry.Category.ToString();
    public string SeverityLabel => Entry.Severity.ToString();
    public string Actor => Entry.Actor;
    public string RemoteIpAddress => string.IsNullOrWhiteSpace(Entry.RemoteIpAddress) ? "—" : Entry.RemoteIpAddress;
    public string Summary => Entry.Summary;
    public string Details => Entry.Details;
}

public sealed partial class ConnectionHistoryViewModel : ObservableObject
{
    private readonly IConnectionHistoryRepository _historyRepository;
    private readonly IActivityLogRepository _activityLogRepository;
    private readonly RemoteDeskOptions _options;

    private readonly List<ConnectionRecord> _allRecords = new();

    public ConnectionHistoryViewModel(
        IConnectionHistoryRepository historyRepository,
        IActivityLogRepository activityLogRepository,
        RemoteDeskOptions options)
    {
        _historyRepository = historyRepository;
        _activityLogRepository = activityLogRepository;
        _options = options;

        Records = new ObservableCollection<ConnectionRecordRowViewModel>();
        ActivityLogs = new ObservableCollection<ActivityLogRowViewModel>();
        DirectionFilters = ["Semua Arah", "Outgoing (Viewer)", "Incoming (Host)"];
        StatusFilters = ["Semua Status", "Completed", "Rejected", "Failed", "Disconnected"];
        SelectedDirectionFilter = DirectionFilters[0];
        SelectedStatusFilter = StatusFilters[0];
    }

    public ObservableCollection<ConnectionRecordRowViewModel> Records { get; }
    public ObservableCollection<ActivityLogRowViewModel> ActivityLogs { get; }
    public IReadOnlyList<string> DirectionFilters { get; }
    public IReadOnlyList<string> StatusFilters { get; }

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private string _selectedDirectionFilter = "Semua Arah";
    [ObservableProperty] private string _selectedStatusFilter = "Semua Status";
    [ObservableProperty] private bool _hasNoRecords = true;
    [ObservableProperty] private bool _hasNoActivityLogs = true;
    [ObservableProperty] private string _statusMessage = string.Empty;

    [ObservableProperty] private int _totalSessionsCount;
    [ObservableProperty] private int _completedSessionsCount;
    [ObservableProperty] private int _rejectedOrFailedCount;
    [ObservableProperty] private string _totalDurationDisplay = "00:00:00";

    partial void OnSearchQueryChanged(string value) => ApplyFilter();
    partial void OnSelectedDirectionFilterChanged(string value) => ApplyFilter();
    partial void OnSelectedStatusFilterChanged(string value) => ApplyFilter();

    [RelayCommand]
    public async Task LoadAsync()
    {
        var items = await _historyRepository.GetRecentAsync(500);
        _allRecords.Clear();
        _allRecords.AddRange(items);

        UpdateStatistics();
        ApplyFilter();

        var logs = await _activityLogRepository.GetRecentAsync(250);
        ActivityLogs.Clear();
        foreach (var entry in logs)
        {
            ActivityLogs.Add(new ActivityLogRowViewModel(entry));
        }

        HasNoActivityLogs = ActivityLogs.Count == 0;
    }

    [RelayCommand]
    private async Task ExportCsvAsync()
    {
        if (Records.Count == 0)
        {
            StatusMessage = "Tidak ada riwayat koneksi untuk diekspor.";
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "Ekspor Riwayat Koneksi LDR ke CSV",
            Filter = "CSV Files (*.csv)|*.csv",
            FileName = $"LDR-ConnectionHistory-{DateTime.Now:yyyyMMdd-HHmm}.csv",
            OverwritePrompt = true
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var csv = ConnectionHistoryCsvExporter.ExportToCsv(Records.Select(r => r.Model));
        await File.WriteAllTextAsync(dialog.FileName, csv);
        StatusMessage = $"Berhasil mengekspor {Records.Count} riwayat koneksi ke {dialog.FileName}.";
    }

    [RelayCommand]
    private void OpenLogFolder()
    {
        try
        {
            Directory.CreateDirectory(_options.LogDirectory);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{_options.LogDirectory}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"Gagal membuka folder log: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ClearHistoryAsync()
    {
        await _historyRepository.ClearAsync();
        await _activityLogRepository.ClearAsync();
        _allRecords.Clear();
        Records.Clear();
        ActivityLogs.Clear();
        UpdateStatistics();
        HasNoRecords = true;
        HasNoActivityLogs = true;
        StatusMessage = "Seluruh riwayat koneksi dan log aktivitas lokal telah dibersihkan.";
    }

    private void UpdateStatistics()
    {
        TotalSessionsCount = _allRecords.Count;
        CompletedSessionsCount = _allRecords.Count(r => r.Status is SessionEndStatus.Completed or SessionEndStatus.Active);
        RejectedOrFailedCount = _allRecords.Count(r => r.Status is SessionEndStatus.Rejected or SessionEndStatus.Failed);

        var totalSeconds = _allRecords.Sum(r => r.Duration.TotalSeconds);
        var ts = TimeSpan.FromSeconds(totalSeconds);
        TotalDurationDisplay = $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}";
    }

    private void ApplyFilter()
    {
        var query = SearchQuery?.Trim() ?? string.Empty;

        var filtered = _allRecords.Where(r =>
        {
            if (SelectedDirectionFilter == "Outgoing (Viewer)" && r.Direction != SessionDirection.OutgoingViewer)
                return false;
            if (SelectedDirectionFilter == "Incoming (Host)" && r.Direction != SessionDirection.IncomingHost)
                return false;
            if (SelectedStatusFilter != "Semua Status" && !string.Equals(r.Status.ToString(), SelectedStatusFilter, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!string.IsNullOrEmpty(query))
            {
                return r.RemoteDeviceName.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || r.RemoteIpAddress.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || r.LocalUser.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || r.Notes.Contains(query, StringComparison.OrdinalIgnoreCase);
            }

            return true;
        }).ToList();

        Records.Clear();
        foreach (var item in filtered)
        {
            Records.Add(new ConnectionRecordRowViewModel(item));
        }

        HasNoRecords = Records.Count == 0;
    }
}
