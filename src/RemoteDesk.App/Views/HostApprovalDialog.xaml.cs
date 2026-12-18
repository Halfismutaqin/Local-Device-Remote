using System.Windows;
using System.Windows.Threading;
using RemoteDesk.Core.Abstractions;

namespace RemoteDesk.App.Views;

public partial class HostApprovalDialog : Window
{
    private readonly DispatcherTimer _timer;
    private int _remainingSeconds;

    public HostApprovalDialog(HostApprovalRequest request)
    {
        InitializeComponent();

        ViewerDeviceText.Text = request.ViewerDeviceName;
        ViewerUserText.Text = string.IsNullOrWhiteSpace(request.ViewerUserName) ? "Tidak diketahui" : request.ViewerUserName;
        ViewerIpText.Text = request.ViewerIpAddress;
        SecurityProtocolText.Text = $"Terenkripsi ({request.SecurityProtocol})";

        _remainingSeconds = Math.Max(5, (int)Math.Ceiling(request.Timeout.TotalSeconds));
        UpdateCountdownLabel();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += OnTimerTick;
        _timer.Start();

        Closed += (_, _) => _timer.Stop();
    }

    public bool IsApproved { get; private set; }
    public bool TimedOut { get; private set; }

    private void OnTimerTick(object? sender, EventArgs e)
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

        UpdateCountdownLabel();
    }

    private void UpdateCountdownLabel()
    {
        CountdownText.Text = $"Otomatis ditolak dalam {_remainingSeconds} detik";
    }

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
}
