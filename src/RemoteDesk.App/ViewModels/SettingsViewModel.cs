using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Configuration;
using RemoteDesk.Core.Models;
using RemoteDesk.Network.Security;

namespace RemoteDesk.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly ISettingsRepository _settingsRepository;
    private readonly INodeCertificateProvider _certificateProvider;
    private readonly IActivityLogRepository _activityLogRepository;
    private readonly RemoteDeskOptions _options;
    private readonly ILogger<SettingsViewModel> _logger;

    public SettingsViewModel(
        ISettingsRepository settingsRepository,
        INodeCertificateProvider certificateProvider,
        IActivityLogRepository activityLogRepository,
        RemoteDeskOptions options,
        ILogger<SettingsViewModel> logger)
    {
        _settingsRepository = settingsRepository;
        _certificateProvider = certificateProvider;
        _activityLogRepository = activityLogRepository;
        _options = options;
        _logger = logger;

        LoadFromOptions();
    }

    [ObservableProperty]
    private string _deviceName = Environment.MachineName;

    [ObservableProperty]
    private int _udpDiscoveryPort = 49152;

    [ObservableProperty]
    private int _tcpControlPort = 49153;

    [ObservableProperty]
    private int _tcpFileTransferPort = 49154;

    [ObservableProperty]
    private bool _requireHostApproval = true;

    [ObservableProperty]
    private bool _enableUnattendedAccess;

    private bool _suppressAutoPersist;

    partial void OnEnableUnattendedAccessChanged(bool value)
    {
        if (_suppressAutoPersist)
        {
            return;
        }

        if (value && string.IsNullOrWhiteSpace(_options.UnattendedPasswordHash))
        {
            SetStatus("Setel Password Unattended Access (minimal 8 karakter) terlebih dahulu, lalu klik 'Setel Password'.", isError: true);
            return;
        }

        _options.EnableUnattendedAccess = value;
        _ = PersistUnattendedFlagAsync(value);
    }

    private async Task PersistUnattendedFlagAsync(bool enabled)
    {
        try
        {
            await _settingsRepository.SetAsync(nameof(RemoteDeskOptions.EnableUnattendedAccess), enabled.ToString());
            RefreshPasswordStatus();
            SetStatus(
                enabled
                    ? "Unattended Access AKTIF — Viewer dapat terhubung langsung menggunakan password."
                    : "Unattended Access dinonaktifkan — koneksi masuk memerlukan persetujuan Host.",
                isError: false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to auto-persist EnableUnattendedAccess flag.");
        }
    }

    [ObservableProperty]
    private bool _hasUnattendedPasswordConfigured;

    [ObservableProperty]
    private string _unattendedPasswordStatusText = "Belum dikonfigurasi";

    [ObservableProperty]
    private bool _enableClipboardSync;

    [ObservableProperty]
    private bool _startHostOnLaunch = true;

    [ObservableProperty]
    private string _certificateFingerprint = string.Empty;

    [ObservableProperty]
    private string _databasePath = string.Empty;

    [ObservableProperty]
    private string _logDirectory = string.Empty;

    [ObservableProperty]
    private string _saveMessage = string.Empty;

    [ObservableProperty]
    private bool _isSaveError;

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        var saved = await _settingsRepository.GetAllAsync(cancellationToken);

        if (saved.TryGetValue(nameof(RemoteDeskOptions.DeviceName), out var name) && !string.IsNullOrWhiteSpace(name))
            _options.DeviceName = name;

        if (saved.TryGetValue(nameof(RemoteDeskOptions.UdpDiscoveryPort), out var udp) && int.TryParse(udp, out var udpVal))
            _options.UdpDiscoveryPort = udpVal;

        if (saved.TryGetValue(nameof(RemoteDeskOptions.TcpControlPort), out var tcp) && int.TryParse(tcp, out var tcpVal))
            _options.TcpControlPort = tcpVal;

        if (saved.TryGetValue(nameof(RemoteDeskOptions.TcpFileTransferPort), out var ft) && int.TryParse(ft, out var ftVal))
            _options.TcpFileTransferPort = ftVal;

        if (saved.TryGetValue(nameof(RemoteDeskOptions.RequireHostApproval), out var req) && bool.TryParse(req, out var reqVal))
            _options.RequireHostApproval = reqVal;

        if (saved.TryGetValue(nameof(RemoteDeskOptions.EnableUnattendedAccess), out var unatt) && bool.TryParse(unatt, out var unattVal))
            _options.EnableUnattendedAccess = unattVal;

        if (saved.TryGetValue(nameof(RemoteDeskOptions.UnattendedPasswordHash), out var hash))
            _options.UnattendedPasswordHash = hash ?? string.Empty;

        if (saved.TryGetValue(nameof(RemoteDeskOptions.EnableClipboardSync), out var clip) && bool.TryParse(clip, out var clipVal))
            _options.EnableClipboardSync = clipVal;

        if (saved.TryGetValue(nameof(RemoteDeskOptions.StartHostOnLaunch), out var start) && bool.TryParse(start, out var startVal))
            _options.StartHostOnLaunch = startVal;

        LoadFromOptions();
    }

    public async Task SetUnattendedPasswordAsync(string newPassword, string confirmPassword)
    {
        if (string.IsNullOrWhiteSpace(newPassword) || newPassword.Length < 8)
        {
            SetStatus("Password Unattended Access minimal harus 8 karakter.", isError: true);
            return;
        }

        if (!string.Equals(newPassword, confirmPassword, StringComparison.Ordinal))
        {
            SetStatus("Konfirmasi password tidak cocok.", isError: true);
            return;
        }

        try
        {
            var hash = PasswordHasher.HashPassword(newPassword);
            _options.UnattendedPasswordHash = hash;
            _options.EnableUnattendedAccess = true;

            _suppressAutoPersist = true;
            EnableUnattendedAccess = true;
            _suppressAutoPersist = false;

            await _settingsRepository.SetAsync(nameof(RemoteDeskOptions.UnattendedPasswordHash), hash);
            await _settingsRepository.SetAsync(nameof(RemoteDeskOptions.EnableUnattendedAccess), bool.TrueString);
            await _activityLogRepository.AddAsync(new ActivityLogEntry
            {
                Category = ActivityCategory.Security,
                Severity = ActivitySeverity.Info,
                Summary = "Password Unattended Access diperbarui & diaktifkan",
                Details = "Disimpan menggunakan PBKDF2-HMAC-SHA256 (Unattended Access otomatis aktif)"
            });
            RefreshPasswordStatus();
            _logger.LogInformation("Administrator configured PBKDF2-SHA256 Unattended Access password hash and enabled Unattended Access.");
            SetStatus("Password Unattended Access tersimpan & fitur Unattended Access langsung AKTIF.", isError: false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save unattended password hash");
            SetStatus($"Gagal menyimpan password: {ex.Message}", isError: true);
        }
    }

    [RelayCommand]
    private async Task ClearUnattendedPasswordAsync()
    {
        _options.UnattendedPasswordHash = string.Empty;
        _options.EnableUnattendedAccess = false;
        _suppressAutoPersist = true;
        EnableUnattendedAccess = false;
        _suppressAutoPersist = false;

        await _settingsRepository.SetAsync(nameof(RemoteDeskOptions.UnattendedPasswordHash), string.Empty);
        await _settingsRepository.SetAsync(nameof(RemoteDeskOptions.EnableUnattendedAccess), bool.FalseString);
        RefreshPasswordStatus();

        _logger.LogInformation("Cleared Unattended Access password and disabled unattended access.");
        SetStatus("Password Unattended Access dihapus dan fitur dinonaktifkan.", isError: false);
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (string.IsNullOrWhiteSpace(DeviceName))
        {
            SetStatus("Nama perangkat tidak boleh kosong.", isError: true);
            return;
        }

        if (!IsValidPort(UdpDiscoveryPort) || !IsValidPort(TcpControlPort) || !IsValidPort(TcpFileTransferPort))
        {
            SetStatus("Semua port harus berada di rentang 1024 sampai 65535.", isError: true);
            return;
        }

        if (TcpControlPort == TcpFileTransferPort)
        {
            SetStatus("Port TCP Remote Control dan Port File Transfer tidak boleh sama.", isError: true);
            return;
        }

        if (EnableUnattendedAccess && string.IsNullOrWhiteSpace(_options.UnattendedPasswordHash))
        {
            SetStatus("Setel Password Unattended Access (minimal 8 karakter) terlebih dahulu sebelum mengaktifkan Unattended Access.", isError: true);
            return;
        }

        try
        {
            _options.DeviceName = DeviceName.Trim();
            _options.UdpDiscoveryPort = UdpDiscoveryPort;
            _options.TcpControlPort = TcpControlPort;
            _options.TcpFileTransferPort = TcpFileTransferPort;
            _options.RequireHostApproval = RequireHostApproval;
            _options.EnableUnattendedAccess = EnableUnattendedAccess;
            _options.EnableClipboardSync = EnableClipboardSync;
            _options.StartHostOnLaunch = StartHostOnLaunch;

            await _settingsRepository.SetAsync(nameof(RemoteDeskOptions.DeviceName), _options.DeviceName);
            await _settingsRepository.SetAsync(nameof(RemoteDeskOptions.UdpDiscoveryPort), _options.UdpDiscoveryPort.ToString());
            await _settingsRepository.SetAsync(nameof(RemoteDeskOptions.TcpControlPort), _options.TcpControlPort.ToString());
            await _settingsRepository.SetAsync(nameof(RemoteDeskOptions.TcpFileTransferPort), _options.TcpFileTransferPort.ToString());
            await _settingsRepository.SetAsync(nameof(RemoteDeskOptions.RequireHostApproval), _options.RequireHostApproval.ToString());
            await _settingsRepository.SetAsync(nameof(RemoteDeskOptions.EnableUnattendedAccess), _options.EnableUnattendedAccess.ToString());
            await _settingsRepository.SetAsync(nameof(RemoteDeskOptions.EnableClipboardSync), _options.EnableClipboardSync.ToString());
            await _settingsRepository.SetAsync(nameof(RemoteDeskOptions.StartHostOnLaunch), _options.StartHostOnLaunch.ToString());
            await _activityLogRepository.AddAsync(new ActivityLogEntry
            {
                Category = ActivityCategory.Settings,
                Severity = ActivitySeverity.Info,
                Summary = "Pengaturan LDR diperbarui",
                Details = $"Approval={_options.RequireHostApproval}, Unattended={_options.EnableUnattendedAccess}, Clipboard={_options.EnableClipboardSync}, Port={_options.TcpControlPort}"
            });

            _logger.LogInformation("Settings persisted to SQLite (DeviceName={DeviceName}, ControlPort={ControlPort}, Unattended={Unattended})",
                _options.DeviceName, _options.TcpControlPort, _options.EnableUnattendedAccess);
            SetStatus("Pengaturan berhasil disimpan ke database lokal.", isError: false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to persist settings");
            SetStatus($"Gagal menyimpan pengaturan: {ex.Message}", isError: true);
        }
    }

    private void LoadFromOptions()
    {
        _suppressAutoPersist = true;
        try
        {
            DeviceName = _options.DeviceName;
            UdpDiscoveryPort = _options.UdpDiscoveryPort;
            TcpControlPort = _options.TcpControlPort;
            TcpFileTransferPort = _options.TcpFileTransferPort;
            RequireHostApproval = _options.RequireHostApproval;
            EnableUnattendedAccess = _options.EnableUnattendedAccess;
            EnableClipboardSync = _options.EnableClipboardSync;
            StartHostOnLaunch = _options.StartHostOnLaunch;
            DatabasePath = _options.DatabasePath;
            LogDirectory = _options.LogDirectory;
            RefreshPasswordStatus();
        }
        finally
        {
            _suppressAutoPersist = false;
        }

        try
        {
            CertificateFingerprint = _certificateProvider.GetFormattedSha256Fingerprint();
        }
        catch
        {
            CertificateFingerprint = "Akan dibuat otomatis saat Host aktif";
        }
    }

    private void RefreshPasswordStatus()
    {
        HasUnattendedPasswordConfigured = !string.IsNullOrWhiteSpace(_options.UnattendedPasswordHash);
        UnattendedPasswordStatusText = HasUnattendedPasswordConfigured
            ? (_options.EnableUnattendedAccess
                ? "AKTIF — Tersimpan aman (PBKDF2-SHA256)"
                : "Terkonfigurasi (Nonaktif — centang untuk mengaktifkan)")
            : "Belum dikonfigurasi";
    }

    private static bool IsValidPort(int port) => port is >= 1024 and <= 65535;

    private void SetStatus(string message, bool isError)
    {
        SaveMessage = message;
        IsSaveError = isError;
    }
}
