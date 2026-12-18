using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Configuration;
using RemoteDesk.Core.Models;

namespace RemoteDesk.App.ViewModels;

public sealed partial class DevicesViewModel : ObservableObject
{
    private readonly INetworkInterfaceService _networkService;
    private readonly IDeviceDiscoveryService _discoveryService;
    private readonly ILanSubnetScanner _subnetScanner;
    private readonly IDeviceRepository _deviceRepository;
    private readonly RemoteDeskOptions _options;

    private readonly List<LanScanHostResult> _allScannedHosts = new();
    private CancellationTokenSource? _scanCts;

    public DevicesViewModel(
        DashboardViewModel dashboardViewModel,
        INetworkInterfaceService networkService,
        IDeviceDiscoveryService discoveryService,
        ILanSubnetScanner subnetScanner,
        IDeviceRepository deviceRepository,
        RemoteDeskOptions options)
    {
        Dashboard = dashboardViewModel;
        _networkService = networkService;
        _discoveryService = discoveryService;
        _subnetScanner = subnetScanner;
        _deviceRepository = deviceRepository;
        _options = options;

        LocalAdapters = new ObservableCollection<LanAdapterInfo>();
        ScannedHosts = new ObservableCollection<LanScanHostResult>();

        _discoveryService.StateChanged += (_, e) => RunOnUiThread(() =>
        {
            IsDiscoveryActive = e.IsRunning;
            DiscoveryStatusMessage = e.StatusMessage;
        });

        IsDiscoveryActive = _discoveryService.IsRunning;
        DiscoveryStatusMessage = _discoveryService.StatusMessage;
        RefreshAdapters();
    }

    public DashboardViewModel Dashboard { get; }
    public ObservableCollection<LanAdapterInfo> LocalAdapters { get; }
    public ObservableCollection<LanScanHostResult> ScannedHosts { get; }

    [ObservableProperty] private bool _isDiscoveryActive;
    [ObservableProperty] private string _discoveryStatusMessage = string.Empty;

    [ObservableProperty] private string _scanStartIp = "192.168.1.1";
    [ObservableProperty] private string _scanEndIp = "192.168.1.254";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartSubnetScan))]
    private bool _isSubnetScanning;

    public bool CanStartSubnetScan => !IsSubnetScanning;
    [ObservableProperty] private double _scanProgressPercent;
    [ObservableProperty] private string _scanStatusText = "Siap memindai seluruh IP komputer yang aktif di jaringan LAN.";
    [ObservableProperty] private string _scanFeedbackMessage = string.Empty;
    [ObservableProperty] private bool _isScanFeedbackError;
    [ObservableProperty] private int _foundHostsCount;
    [ObservableProperty] private int _ldrActiveHostsCount;
    [ObservableProperty] private bool _showLdrOnly;
    [ObservableProperty] private bool _hasNoScannedHosts = true;

    partial void OnShowLdrOnlyChanged(bool value) => ApplyScanFilter();

    [RelayCommand]
    public void RefreshAdapters()
    {
        LocalAdapters.Clear();
        var adapters = _networkService.GetActiveLanAdapters();
        foreach (var adapter in adapters)
        {
            LocalAdapters.Add(adapter);
        }

        if (adapters.Count > 0 && string.IsNullOrWhiteSpace(ScanFeedbackMessage) && !IsSubnetScanning)
        {
            var primary = adapters[0];
            var (start, end) = _subnetScanner.GetDefaultRangeForAdapter(primary.IpAddress, primary.SubnetMask);
            ScanStartIp = start;
            ScanEndIp = end;
        }

        IsDiscoveryActive = _discoveryService.IsRunning;
        DiscoveryStatusMessage = _discoveryService.StatusMessage;
    }

    [RelayCommand]
    private void UseAdapterRange(LanAdapterInfo? adapter)
    {
        if (adapter is null)
        {
            return;
        }

        var (start, end) = _subnetScanner.GetDefaultRangeForAdapter(adapter.IpAddress, adapter.SubnetMask);
        ScanStartIp = start;
        ScanEndIp = end;
        SetScanFeedback($"Rentang IP diatur ke subnet {adapter.Name}: {start} – {end}", isError: false);
    }

    [RelayCommand]
    private async Task ScanLanAsync()
    {
        RefreshAdapters();
        await _discoveryService.TriggerScanAsync();
    }

    [RelayCommand]
    public async Task StartSubnetScanAsync()
    {
        if (IsSubnetScanning)
        {
            return;
        }

        _scanCts?.Dispose();
        _scanCts = new CancellationTokenSource();
        var ct = _scanCts.Token;

        IsSubnetScanning = true;
        ScanProgressPercent = 0;
        ScanFeedbackMessage = string.Empty;
        IsScanFeedbackError = false;
        _allScannedHosts.Clear();
        ScannedHosts.Clear();
        FoundHostsCount = 0;
        LdrActiveHostsCount = 0;
        HasNoScannedHosts = true;
        ScanStatusText = $"Memindai rentang {ScanStartIp} – {ScanEndIp} (Ping + ARP + cek port LDR {_options.TcpControlPort})...";

        // Also broadcast UDP discovery in parallel so LDR peers update immediately
        _ = _discoveryService.TriggerScanAsync(ct);

        var progress = new Progress<LanScanProgress>(p =>
        {
            ScanProgressPercent = p.ProgressPercent;
            if (p.DiscoveredHost is not null)
            {
                _allScannedHosts.Add(p.DiscoveredHost);
                UpdateScanCounters();
                if (!ShowLdrOnly || p.DiscoveredHost.IsLdrPortOpen || p.DiscoveredHost.IsLocalMachine)
                {
                    ScannedHosts.Add(p.DiscoveredHost);
                    HasNoScannedHosts = ScannedHosts.Count == 0;
                }
            }

            ScanStatusText = $"Memindai {p.ScannedCount} / {p.TotalCount} IP • Ditemukan {FoundHostsCount} perangkat ({LdrActiveHostsCount} LDR Aktif)";
        });

        try
        {
            var sorted = await _subnetScanner.ScanRangeAsync(
                ScanStartIp.Trim(),
                ScanEndIp.Trim(),
                _options.TcpControlPort,
                progress,
                ct);

            _allScannedHosts.Clear();
            _allScannedHosts.AddRange(sorted);
            UpdateScanCounters();
            ApplyScanFilter();

            ScanProgressPercent = 100;
            ScanStatusText = ct.IsCancellationRequested
                ? $"Pemindaian dihentikan — ditemukan {FoundHostsCount} perangkat ({LdrActiveHostsCount} LDR Aktif)."
                : $"Selesai — ditemukan {FoundHostsCount} komputer aktif di LAN ({LdrActiveHostsCount} siap remote LDR).";
        }
        catch (ArgumentException ex)
        {
            SetScanFeedback(ex.Message, isError: true);
            ScanStatusText = "Rentang IP tidak valid.";
        }
        catch (OperationCanceledException)
        {
            ScanStatusText = $"Pemindaian dibatalkan — ditemukan {FoundHostsCount} perangkat.";
        }
        catch (Exception ex)
        {
            SetScanFeedback($"Gagal memindai jaringan LAN: {ex.Message}", isError: true);
            ScanStatusText = "Terjadi kesalahan saat memindai jaringan.";
        }
        finally
        {
            IsSubnetScanning = false;
        }
    }

    [RelayCommand]
    private void CancelSubnetScan()
    {
        if (IsSubnetScanning)
        {
            _scanCts?.Cancel();
            ScanStatusText = "Menghentikan pemindaian...";
        }
    }

    [RelayCommand]
    private async Task SaveScannedHostAsync(LanScanHostResult? host)
    {
        if (host is null || host.IsLocalMachine)
        {
            return;
        }

        try
        {
            var name = string.IsNullOrWhiteSpace(host.HostName) ? $"PC-{host.IpAddress}" : host.HostName;
            await _deviceRepository.UpsertAsync(new DeviceInfo
            {
                DeviceName = name,
                IpAddress = host.IpAddress,
                Port = _options.TcpControlPort,
                OsVersion = host.IsLdrPortOpen ? "Windows (LDR Aktif)" : "Perangkat LAN",
                Status = host.IsLdrPortOpen ? DeviceStatus.Online : DeviceStatus.Offline,
                IsManuallyAdded = true,
                LastSeenUtc = DateTimeOffset.UtcNow,
                LatencyMs = host.LatencyMs
            });

            await Dashboard.RefreshDevicesCommand.ExecuteAsync(null);
            SetScanFeedback($"Perangkat '{name}' ({host.IpAddress}) disimpan ke daftar perangkat LAN.", isError: false);
        }
        catch (Exception ex)
        {
            SetScanFeedback($"Gagal menyimpan perangkat: {ex.Message}", isError: true);
        }
    }

    [RelayCommand]
    private async Task ConnectScannedHostAsync(LanScanHostResult? host)
    {
        if (host is null || host.IsLocalMachine)
        {
            return;
        }

        Dashboard.TargetIpInput = host.IpAddress;
        SetScanFeedback($"Menghubungkan ke {host.IpAddress}...", isError: false);
        await Dashboard.ConnectToTargetCommand.ExecuteAsync(null);
        SetScanFeedback(Dashboard.FeedbackMessage, isError: Dashboard.IsFeedbackError);
    }

    private void UpdateScanCounters()
    {
        FoundHostsCount = _allScannedHosts.Count;
        LdrActiveHostsCount = _allScannedHosts.Count(h => h.IsLdrPortOpen && !h.IsLocalMachine);
    }

    private void ApplyScanFilter()
    {
        ScannedHosts.Clear();
        foreach (var host in _allScannedHosts)
        {
            if (ShowLdrOnly && !host.IsLdrPortOpen && !host.IsLocalMachine)
            {
                continue;
            }

            ScannedHosts.Add(host);
        }

        HasNoScannedHosts = ScannedHosts.Count == 0;
    }

    private void SetScanFeedback(string message, bool isError)
    {
        ScanFeedbackMessage = message;
        IsScanFeedbackError = isError;
    }

    private static void RunOnUiThread(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.BeginInvoke(action);
        }
    }
}
