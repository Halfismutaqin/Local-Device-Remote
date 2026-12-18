using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Configuration;
using RemoteDesk.Core.Models;
using RemoteDesk.Core.Validation;

namespace RemoteDesk.App.ViewModels;

public sealed partial class DashboardViewModel : ObservableObject
{
    private readonly IDeviceRepository _deviceRepository;
    private readonly INetworkInterfaceService _networkService;
    private readonly IHostService _hostService;
    private readonly IViewerSessionManager _viewerSessionManager;
    private readonly IDeviceDiscoveryService _discoveryService;
    private readonly Services.IRemoteSessionWindowService _windowService;
    private readonly RemoteDeskOptions _options;
    private readonly ILogger<DashboardViewModel> _logger;

    private readonly List<DeviceItemViewModel> _allDevices = new();
    private readonly SemaphoreSlim _reloadGate = new(1, 1);
    private int _lastActiveViewerSessionCount;

    public DashboardViewModel(
        IDeviceRepository deviceRepository,
        INetworkInterfaceService networkService,
        IHostService hostService,
        IViewerSessionManager viewerSessionManager,
        IDeviceDiscoveryService discoveryService,
        Services.IRemoteSessionWindowService windowService,
        RemoteDeskOptions options,
        ILogger<DashboardViewModel> logger)
    {
        _deviceRepository = deviceRepository;
        _networkService = networkService;
        _hostService = hostService;
        _viewerSessionManager = viewerSessionManager;
        _discoveryService = discoveryService;
        _windowService = windowService;
        _options = options;
        _logger = logger;

        FilteredDevices = new ObservableCollection<DeviceItemViewModel>();

        _hostService.StateChanged += (_, _) => RunOnUiThread(RefreshLocalHostInfo);
        _hostService.IncomingSessionsChanged += (_, _) => RunOnUiThread(RefreshConnectionCounters);
        _viewerSessionManager.ActiveSessionsChanged += (_, _) => RunOnUiThread(() =>
        {
            RefreshConnectionCounters();
            var currentCount = _viewerSessionManager.ActiveSessionCount;
            if (currentCount != _lastActiveViewerSessionCount)
            {
                _lastActiveViewerSessionCount = currentCount;
                _ = LoadDevicesAsync();
            }
        });
        _viewerSessionManager.SessionDisconnected += (_, e) => RunOnUiThread(() =>
        {
            RefreshConnectionCounters();
            SetFeedback($"Sesi dengan {e.RemoteDeviceName} ({e.RemoteIpAddress}) berakhir: {e.Reason}", isError: false);
            _ = LoadDevicesAsync();
        });
        _discoveryService.StateChanged += (_, e) => RunOnUiThread(() => UpdateDiscoveryStatus(e.IsRunning, e.StatusMessage));
        _discoveryService.DevicesChanged += (_, _) => RunOnUiThread(() => _ = LoadDevicesAsync());

        RefreshLocalHostInfo();
        UpdateDiscoveryStatus(_discoveryService.IsRunning, _discoveryService.StatusMessage);
    }

    public ObservableCollection<DeviceItemViewModel> FilteredDevices { get; }

    [ObservableProperty]
    private string _targetIpInput = string.Empty;

    [ObservableProperty]
    private string _accessPasswordInput = string.Empty;

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private bool _showFavoritesOnly;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isAddDevicePanelOpen;

    [ObservableProperty]
    private string _newDeviceName = string.Empty;

    [ObservableProperty]
    private string _newDeviceIp = string.Empty;

    [ObservableProperty]
    private string _feedbackMessage = string.Empty;

    [ObservableProperty]
    private bool _isFeedbackError;

    [ObservableProperty]
    private int _onlineDevicesCount;

    [ObservableProperty]
    private int _activeConnectionsCount;

    [ObservableProperty]
    private int _savedDevicesCount;

    [ObservableProperty]
    private int _favoriteDevicesCount;

    [ObservableProperty]
    private string _localMachineName = Environment.MachineName;

    [ObservableProperty]
    private string _localIpAddress = "127.0.0.1";

    [ObservableProperty]
    private int _controlPort;

    [ObservableProperty]
    private HostServiceState _hostState;

    [ObservableProperty]
    private string _hostStatusText = string.Empty;

    [ObservableProperty]
    private string _hostToggleButtonLabel = "Jeda Host";

    [ObservableProperty]
    private bool _isDiscoveryActive;

    [ObservableProperty]
    private string _discoveryStatusText = string.Empty;

    [ObservableProperty]
    private bool _hasNoDevices = true;

    partial void OnSearchQueryChanged(string value) => ApplyFilter();

    partial void OnShowFavoritesOnlyChanged(bool value) => ApplyFilter();

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        RefreshLocalHostInfo();
        UpdateDiscoveryStatus(_discoveryService.IsRunning, _discoveryService.StatusMessage);
        await LoadDevicesAsync(cancellationToken);
    }

    [RelayCommand]
    public async Task RefreshDevicesAsync()
    {
        RefreshLocalHostInfo();
        await _discoveryService.TriggerScanAsync();
        await LoadDevicesAsync();
        SetFeedback("Pemindaian UDP broadcast LAN dikirim. Perangkat yang online akan muncul otomatis.", isError: false);
    }

    [RelayCommand]
    private async Task ConnectToTargetAsync()
    {
        IsBusy = true;
        try
        {
            var password = string.IsNullOrWhiteSpace(AccessPasswordInput) ? null : AccessPasswordInput;
            var result = await _viewerSessionManager.ConnectAsync(TargetIpInput, accessPassword: password);

            if (!result.Succeeded
                && result.RequiresCertificateTrustConfirmation
                && !string.IsNullOrWhiteSpace(result.TargetIpAddress)
                && !string.IsNullOrWhiteSpace(result.ObservedCertFingerprint))
            {
                var confirm = MessageBox.Show(
                    $"Sertifikat TLS komputer {result.TargetIpAddress} telah berubah.\n\n" +
                    $"Hal ini normal jika LDR (Local Device Remote) baru saja diinstal ulang atau data lokalnya direset di komputer tujuan.\n\n" +
                    $"Fingerprint Lama:\n{result.ExpectedCertFingerprint}\n\n" +
                    $"Fingerprint Baru:\n{result.ObservedCertFingerprint}\n\n" +
                    $"Pastikan fingerprint baru sesuai dengan menu Settings di komputer tujuan.\n" +
                    $"Apakah Anda ingin mempercayai sertifikat baru ini dan melanjutkan koneksi?",
                    "Verifikasi Perubahan Sertifikat TLS — LDR",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning,
                    MessageBoxResult.No);

                if (confirm == MessageBoxResult.Yes)
                {
                    await _viewerSessionManager.TrustCertificateAsync(result.TargetIpAddress, result.ObservedCertFingerprint);
                    result = await _viewerSessionManager.ConnectAsync(TargetIpInput, accessPassword: password);
                }
            }

            SetFeedback(result.Message, isError: !result.Succeeded);
            if (result.Succeeded)
            {
                AccessPasswordInput = string.Empty;
                RefreshConnectionCounters();
                await LoadDevicesAsync();
                if (result.Session is not null)
                {
                    _windowService.OpenOrActivateSessionWindow(result.Session);
                }
            }
            else if (!string.IsNullOrWhiteSpace(AccessPasswordInput)
                     && result.Message.Contains("Unattended Access tidak diaktifkan", StringComparison.OrdinalIgnoreCase))
            {
                // Clear stale password input so reconnecting via Host Approval works cleanly
                AccessPasswordInput = string.Empty;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error while validating/connecting to {Target}", TargetIpInput);
            SetFeedback($"Terjadi kesalahan saat memproses koneksi: {ex.Message}", isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ConnectToDeviceAsync(DeviceItemViewModel? device)
    {
        if (device is null)
        {
            return;
        }

        TargetIpInput = device.Port == _options.TcpControlPort
            ? device.IpAddress
            : device.EndpointDisplay;

        await ConnectToTargetAsync();
    }

    [RelayCommand]
    private void ToggleAddDevicePanel()
    {
        IsAddDevicePanelOpen = !IsAddDevicePanelOpen;
        if (!IsAddDevicePanelOpen)
        {
            NewDeviceName = string.Empty;
            NewDeviceIp = string.Empty;
        }
    }

    [RelayCommand]
    private async Task AddManualDeviceAsync()
    {
        var validation = IpAddressValidator.ParseAndValidate(NewDeviceIp, _options.TcpControlPort);
        if (!validation.IsValid || string.IsNullOrWhiteSpace(validation.NormalizedIp))
        {
            SetFeedback(validation.ErrorMessage ?? "Alamat IP tidak valid.", isError: true);
            return;
        }

        if (!validation.IsPrivateOrLoopbackLan)
        {
            SetFeedback("Hanya alamat IP jaringan lokal (LAN) yang diperbolehkan.", isError: true);
            return;
        }

        var name = string.IsNullOrWhiteSpace(NewDeviceName)
            ? $"PC-{validation.NormalizedIp}"
            : NewDeviceName.Trim();

        var device = new DeviceInfo
        {
            DeviceName = name,
            IpAddress = validation.NormalizedIp,
            Port = validation.Port,
            OsVersion = "Windows (Manual)",
            Status = DeviceStatus.Offline,
            IsManuallyAdded = true,
            IsFavorite = false,
            LastSeenUtc = DateTimeOffset.UtcNow
        };

        try
        {
            await _deviceRepository.UpsertAsync(device);
            _logger.LogInformation("Added manual LAN device {Name} ({Ip}:{Port})", device.DeviceName, device.IpAddress, device.Port);

            NewDeviceName = string.Empty;
            NewDeviceIp = string.Empty;
            IsAddDevicePanelOpen = false;

            await LoadDevicesAsync();
            await _discoveryService.TriggerScanAsync();
            SetFeedback($"Perangkat '{device.DeviceName}' ({device.IpAddress}) disimpan dan status LAN sedang diperiksa.", isError: false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save manual device {Ip}", validation.NormalizedIp);
            SetFeedback($"Gagal menyimpan perangkat: {ex.Message}", isError: true);
        }
    }

    [RelayCommand]
    private async Task ToggleFavoriteAsync(DeviceItemViewModel? device)
    {
        if (device is null)
        {
            return;
        }

        var targetState = !device.IsFavorite;
        await _deviceRepository.SetFavoriteAsync(device.Id, targetState);
        device.IsFavorite = targetState;
        UpdateDeviceCounters();
        ApplyFilter();
    }

    [RelayCommand]
    private async Task DeleteDeviceAsync(DeviceItemViewModel? device)
    {
        if (device is null)
        {
            return;
        }

        await _deviceRepository.DeleteAsync(device.Id);
        _allDevices.Remove(device);
        UpdateDeviceCounters();
        ApplyFilter();
        SetFeedback($"Perangkat '{device.DeviceName}' dihapus dari daftar lokal.", isError: false);
    }

    [RelayCommand]
    private async Task ToggleHostStateAsync()
    {
        if (_hostService.State == HostServiceState.Ready)
        {
            await _hostService.PauseHostAsync();
            SetFeedback("Layanan Host dijeda. Komputer ini sementara tidak menerima koneksi masuk.", isError: false);
        }
        else
        {
            await _hostService.ResumeHostAsync();
            SetFeedback("Layanan Host aktif kembali dan siap menerima koneksi LAN.", isError: false);
        }

        RefreshLocalHostInfo();
    }

    [RelayCommand]
    private void CopyLocalAddress()
    {
        try
        {
            Clipboard.SetText(LocalIpAddress);
            SetFeedback($"Alamat IP lokal {LocalIpAddress} disalin ke clipboard.", isError: false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to copy local IP address to clipboard");
            SetFeedback($"IP lokal Anda: {LocalIpAddress}", isError: false);
        }
    }

    [RelayCommand]
    private void ClearFeedback()
    {
        FeedbackMessage = string.Empty;
    }

    private async Task LoadDevicesAsync(CancellationToken cancellationToken = default)
    {
        await _reloadGate.WaitAsync(cancellationToken);
        IsBusy = true;
        try
        {
            var devices = await _deviceRepository.GetAllAsync(cancellationToken);
            _allDevices.Clear();
            foreach (var device in devices)
            {
                _allDevices.Add(new DeviceItemViewModel(device));
            }

            UpdateDeviceCounters();
            ApplyFilter();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load devices from SQLite");
            SetFeedback($"Gagal memuat daftar perangkat: {ex.Message}", isError: true);
        }
        finally
        {
            IsBusy = false;
            _reloadGate.Release();
        }
    }

    private void RefreshLocalHostInfo()
    {
        var endpoint = _networkService.GetLocalEndpointInfo(
            _options.DeviceName,
            _options.TcpControlPort,
            _options.UdpDiscoveryPort,
            _hostService.State);

        LocalMachineName = _options.DeviceName;
        LocalIpAddress = endpoint.PrimaryIpAddress;
        ControlPort = endpoint.ControlPort;
        HostState = _hostService.State;
        HostStatusText = _hostService.State switch
        {
            HostServiceState.Ready => "Siap Menerima Koneksi",
            HostServiceState.Paused => "Host Dijeda",
            HostServiceState.Error => "Gangguan Host",
            _ => "Host Nonaktif"
        };
        HostToggleButtonLabel = _hostService.State == HostServiceState.Ready ? "Jeda Host" : "Aktifkan Host";
        RefreshConnectionCounters();
    }

    private void UpdateDiscoveryStatus(bool isRunning, string statusMessage)
    {
        IsDiscoveryActive = isRunning;
        DiscoveryStatusText = string.IsNullOrWhiteSpace(statusMessage)
            ? (isRunning ? $"UDP Discovery aktif (Port {_options.UdpDiscoveryPort})" : "UDP Discovery tidak aktif")
            : statusMessage;
    }

    private void RefreshConnectionCounters()
    {
        ActiveConnectionsCount = _viewerSessionManager.ActiveSessionCount + _hostService.ActiveIncomingSessions;
    }

    private void UpdateDeviceCounters()
    {
        SavedDevicesCount = _allDevices.Count;
        OnlineDevicesCount = _allDevices.Count(d => d.Status is DeviceStatus.Online or DeviceStatus.Connected);
        FavoriteDevicesCount = _allDevices.Count(d => d.IsFavorite);
    }

    private void ApplyFilter()
    {
        var query = SearchQuery?.Trim() ?? string.Empty;

        var filtered = _allDevices
            .Where(d => !ShowFavoritesOnly || d.IsFavorite)
            .Where(d => string.IsNullOrEmpty(query)
                || d.DeviceName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || d.IpAddress.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(d => d.IsFavorite)
            .ThenByDescending(d => d.Status == DeviceStatus.Online)
            .ThenBy(d => d.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        FilteredDevices.Clear();
        foreach (var item in filtered)
        {
            FilteredDevices.Add(item);
        }

        HasNoDevices = FilteredDevices.Count == 0;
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
        {
            action();
        }
        else
        {
            dispatcher.BeginInvoke(action);
        }
    }
}
