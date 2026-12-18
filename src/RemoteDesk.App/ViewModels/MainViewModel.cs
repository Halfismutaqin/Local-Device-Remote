using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteDesk.Core.Models;

namespace RemoteDesk.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    public MainViewModel(
        DashboardViewModel dashboardViewModel,
        DevicesViewModel devicesViewModel,
        RemoteSessionsViewModel remoteSessionsViewModel,
        FileTransferViewModel fileTransferViewModel,
        ConnectionHistoryViewModel connectionHistoryViewModel,
        SettingsViewModel settingsViewModel)
    {
        Dashboard = dashboardViewModel;
        Devices = devicesViewModel;
        RemoteSessions = remoteSessionsViewModel;
        FileTransfer = fileTransferViewModel;
        ConnectionHistory = connectionHistoryViewModel;
        Settings = settingsViewModel;

        SelectedSection = NavigationSection.Dashboard;
        CurrentPageViewModel = Dashboard;
        PageTitle = "Dashboard";
        PageSubtitle = "Ringkasan perangkat LAN, status host lokal, dan akses cepat remote desktop";
    }

    public DashboardViewModel Dashboard { get; }
    public DevicesViewModel Devices { get; }
    public RemoteSessionsViewModel RemoteSessions { get; }
    public FileTransferViewModel FileTransfer { get; }
    public ConnectionHistoryViewModel ConnectionHistory { get; }
    public SettingsViewModel Settings { get; }

    [ObservableProperty]
    private NavigationSection _selectedSection;

    [ObservableProperty]
    private ObservableObject _currentPageViewModel;

    [ObservableProperty]
    private string _pageTitle;

    [ObservableProperty]
    private string _pageSubtitle;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await Settings.LoadAsync(cancellationToken);
        await Dashboard.InitializeAsync(cancellationToken);
        await ConnectionHistory.LoadAsync();
    }

    [RelayCommand]
    public async Task OpenIpScannerAsync()
    {
        await NavigateAsync(NavigationSection.Devices);
        if (!Devices.IsSubnetScanning)
        {
            await Devices.StartSubnetScanAsync();
        }
    }

    [RelayCommand]
    public async Task NavigateAsync(NavigationSection section)
    {
        SelectedSection = section;

        switch (section)
        {
            case NavigationSection.Dashboard:
                CurrentPageViewModel = Dashboard;
                PageTitle = "Dashboard";
                PageSubtitle = "Ringkasan perangkat LAN, status host lokal, dan akses cepat remote desktop";
                break;

            case NavigationSection.Devices:
                CurrentPageViewModel = Devices;
                PageTitle = "Devices";
                PageSubtitle = "Daftar perangkat jaringan lokal, adapter LAN aktif, dan manajemen favorit";
                Devices.RefreshAdapters();
                break;

            case NavigationSection.RemoteSessions:
                CurrentPageViewModel = RemoteSessions;
                PageTitle = "Remote Sessions";
                PageSubtitle = "Kelola sesi remote aktif (Viewer & Host) secara real-time";
                RemoteSessions.ReloadSessions();
                break;

            case NavigationSection.FileTransfer:
                CurrentPageViewModel = FileTransfer;
                PageTitle = "File Transfer";
                PageSubtitle = "Kirim dan terima file antar komputer LAN dengan persetujuan penerima";
                FileTransfer.RefreshSessions();
                break;

            case NavigationSection.ConnectionHistory:
                CurrentPageViewModel = ConnectionHistory;
                PageTitle = "Connection History";
                PageSubtitle = "Audit log riwayat koneksi masuk dan keluar yang tersimpan lokal";
                await ConnectionHistory.LoadAsync();
                break;

            case NavigationSection.Settings:
                CurrentPageViewModel = Settings;
                PageTitle = "Settings";
                PageSubtitle = "Konfigurasi port LAN, keamanan akses host, dan penyimpanan lokal";
                await Settings.LoadAsync();
                break;
        }
    }
}
