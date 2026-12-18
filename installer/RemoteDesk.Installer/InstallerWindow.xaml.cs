using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace RemoteDesk.Installer;

public partial class InstallerWindow : Window
{
    private readonly InstallOptions _options;
    private readonly bool _isElevated;
    private readonly InstallEngine _engine = new();
    private bool _isBusy;
    private string? _installedExePath;

    public InstallerWindow(InstallOptions options, bool isElevated)
    {
        InitializeComponent();
        _options = options;
        _isElevated = isElevated;

        var version = typeof(InstallerWindow).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        VersionBadge.Text = $"v{version}";

        if (_options.IsUninstall)
        {
            ConfigureUninstallMode();
        }
        else
        {
            ConfigureInstallMode();
        }
    }

    private void ConfigureInstallMode()
    {
        InstallConfigPanel.Visibility = Visibility.Visible;
        UninstallConfigPanel.Visibility = Visibility.Collapsed;
        ActionButton.Content = "Pasang LDR";
        SubtitleText.Text = "Installer Peer-to-Peer Remote Desktop LAN — Host & Viewer Terpadu";

        PerUserRadio.IsChecked = !_options.AllUsers;
        AllUsersRadio.IsChecked = _options.AllUsers;
        InstallDirTextBox.Text = _options.InstallDirectory;
        DesktopShortcutCheckBox.IsChecked = _options.CreateDesktopShortcut;
        StartMenuShortcutCheckBox.IsChecked = _options.CreateStartMenuShortcut;
        AutoStartCheckBox.IsChecked = _options.RunAtStartup;

        UpdateElevationBanner();
    }

    private void ConfigureUninstallMode()
    {
        InstallConfigPanel.Visibility = Visibility.Collapsed;
        UninstallConfigPanel.Visibility = Visibility.Visible;
        ActionButton.Content = "Hapus LDR";
        SubtitleText.Text = "Menghapus instalasi LDR (Local Device Remote) dari komputer ini";
        UninstallPathInfo.Text = $"Lokasi instalasi yang akan dihapus:\n{_options.InstallDirectory}";
        RemoveDataCheckBox.IsChecked = _options.RemoveUserDataOnUninstall;
        StatusText.Text = "Klik 'Hapus LDR' untuk memulai proses uninstall.";
    }

    private void ScopeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        var allUsers = AllUsersRadio.IsChecked == true;
        _options.AllUsers = allUsers;
        InstallDirTextBox.Text = InstallOptions.GetDefaultInstallDirectory(allUsers);
        UpdateElevationBanner();
    }

    private void UpdateElevationBanner()
    {
        var needsAdmin = !_isElevated && AllUsersRadio.IsChecked == true;
        ElevationBanner.Visibility = needsAdmin ? Visibility.Visible : Visibility.Collapsed;
        ActionButton.IsEnabled = !_isBusy && !needsAdmin;
    }

    private void ElevateButton_Click(object sender, RoutedEventArgs e)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return;
        }

        try
        {
            var args = _options.IsUninstall
                ? $"/uninstall /allusers /dir=\"{_options.InstallDirectory}\""
                : $"/install /allusers /dir=\"{InstallDirTextBox.Text.Trim()}\"";

            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = args,
                UseShellExecute = true,
                Verb = "runas"
            });

            Close();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Elevasi dibatalkan atau gagal: {ex.Message}";
        }
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Pilih folder tujuan instalasi LDR (Local Device Remote)",
            InitialDirectory = Directory.Exists(InstallDirTextBox.Text)
                ? InstallDirTextBox.Text
                : Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
        };

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            InstallDirTextBox.Text = dialog.FolderName;
        }
    }

    private async void ActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            return;
        }

        _isBusy = true;
        SetControlsEnabled(false);

        var progress = new Progress<InstallProgress>(p =>
        {
            InstallProgressBar.Value = p.Percentage;
            PercentText.Text = $"{p.Percentage}%";
            StatusText.Text = p.Message;
        });

        InstallResult result;
        if (_options.IsUninstall)
        {
            _options.RemoveUserDataOnUninstall = RemoveDataCheckBox.IsChecked == true;
            result = await _engine.UninstallAsync(_options, progress);
        }
        else
        {
            _options.AllUsers = AllUsersRadio.IsChecked == true;
            _options.InstallDirectory = InstallDirTextBox.Text.Trim();
            _options.CreateDesktopShortcut = DesktopShortcutCheckBox.IsChecked == true;
            _options.CreateStartMenuShortcut = StartMenuShortcutCheckBox.IsChecked == true;
            _options.RunAtStartup = AutoStartCheckBox.IsChecked == true;
            _options.ConfigureFirewall = false;

            result = await _engine.InstallAsync(_options, progress);
        }

        _isBusy = false;

        if (result.Success)
        {
            StatusText.Text = result.Message;
            ActionButton.Visibility = Visibility.Collapsed;
            CloseButton.Content = "Selesai";
            CloseButton.IsEnabled = true;

            if (!_options.IsUninstall && !string.IsNullOrWhiteSpace(result.InstalledExecutablePath))
            {
                _installedExePath = result.InstalledExecutablePath;
                LaunchButton.Visibility = Visibility.Visible;
                LaunchButton.IsEnabled = true;
            }
            else
            {
                CloseButton.Focus();
            }
        }
        else
        {
            StatusText.Text = result.Message;
            MessageBox.Show(this, result.Message, "LDR Setup", MessageBoxButton.OK, MessageBoxImage.Error);
            SetControlsEnabled(true);
        }
    }

    private void LaunchButton_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_installedExePath) && File.Exists(_installedExePath))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = _installedExePath,
                WorkingDirectory = Path.GetDirectoryName(_installedExePath) ?? string.Empty,
                UseShellExecute = true
            });
        }

        Close();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_isBusy)
        {
            Close();
        }
    }

    private void SetControlsEnabled(bool enabled)
    {
        PerUserRadio.IsEnabled = enabled;
        AllUsersRadio.IsEnabled = enabled;
        InstallDirTextBox.IsEnabled = enabled;
        BrowseButton.IsEnabled = enabled;
        DesktopShortcutCheckBox.IsEnabled = enabled;
        StartMenuShortcutCheckBox.IsEnabled = enabled;
        AutoStartCheckBox.IsEnabled = enabled;
        RemoveDataCheckBox.IsEnabled = enabled;
        ActionButton.IsEnabled = enabled;
        CloseButton.IsEnabled = enabled;
    }
}
