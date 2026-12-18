using System.Windows;
using System.Windows.Threading;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Models;

namespace RemoteDesk.App.Views;

public partial class FileTransferApprovalDialog : Window
{
    private readonly DispatcherTimer _timer;
    private int _remainingSeconds;

    public FileTransferApprovalDialog(FileTransferApprovalRequest request)
    {
        InitializeComponent();

        bool isUpload = request.Direction == FileTransferDirection.Upload;
        HeadlineText.Text = isUpload ? "Terima File Masuk ke Komputer Ini?" : "Izinkan Komputer Remote Mengunduh File?";
        DirectionText.Text = isUpload ? "Upload Masuk (Viewer → Komputer Ini)" : "Download Keluar (Komputer Ini → Viewer)";
        FileNameText.Text = request.FileName;
        FileSizeText.Text = FormatBytes(request.FileSizeBytes);
        TargetDirText.Text = string.IsNullOrWhiteSpace(request.TargetDirectory) ? "Folder Default LDR" : request.TargetDirectory;
        RequesterText.Text = $"{request.RemoteDeviceName} ({request.RemoteIpAddress}) • User: {request.RemoteUserName}";

        if (request.WillOverwriteExisting)
        {
            OverwriteWarningBanner.Visibility = Visibility.Visible;
        }

        _remainingSeconds = Math.Max(5, (int)Math.Ceiling(request.Timeout.TotalSeconds));
        UpdateCountdown();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) =>
        {
            _remainingSeconds--;
            if (_remainingSeconds <= 0)
            {
                _timer.Stop();
                TimedOut = true;
                IsApproved = false;
                DialogResult = false;
                Close();
                return;
            }
            UpdateCountdown();
        };
        _timer.Start();

        Closed += (_, _) => _timer.Stop();
    }

    public bool IsApproved { get; private set; }
    public bool TimedOut { get; private set; }

    private void UpdateCountdown() => CountdownText.Text = $"Otomatis ditolak dalam {_remainingSeconds} detik";

    private void ApproveButton_Click(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        IsApproved = true;
        DialogResult = true;
        Close();
    }

    private void RejectButton_Click(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        IsApproved = false;
        DialogResult = false;
        Close();
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):0.2} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):0.2} GB";
    }
}
