using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using RemoteDesk.Core.Models;

namespace RemoteDesk.App.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var flag = value is bool b && b;
        if (Invert) flag = !flag;
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is Visibility v && (Invert ? v != Visibility.Visible : v == Visibility.Visible);
}

public sealed class NonEmptyStringToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is string s && !string.IsNullOrWhiteSpace(s) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class DeviceStatusToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush OnlineBrush = new(Color.FromRgb(34, 197, 94));
    private static readonly SolidColorBrush ConnectingBrush = new(Color.FromRgb(245, 158, 11));
    private static readonly SolidColorBrush ConnectedBrush = new(Color.FromRgb(56, 189, 248));
    private static readonly SolidColorBrush OfflineBrush = new(Color.FromRgb(100, 116, 139));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is DeviceStatus status
            ? status switch
            {
                DeviceStatus.Online => OnlineBrush,
                DeviceStatus.Connecting => ConnectingBrush,
                DeviceStatus.Connected => ConnectedBrush,
                _ => OfflineBrush
            }
            : OfflineBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class DeviceStatusToLabelConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is DeviceStatus status
            ? status switch
            {
                DeviceStatus.Online => "Online",
                DeviceStatus.Connecting => "Menghubungkan...",
                DeviceStatus.Connected => "Terhubung",
                _ => "Offline"
            }
            : "Offline";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class HostStateToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush ReadyBrush = new(Color.FromRgb(34, 197, 94));
    private static readonly SolidColorBrush PausedBrush = new(Color.FromRgb(245, 158, 11));
    private static readonly SolidColorBrush ErrorBrush = new(Color.FromRgb(239, 68, 68));
    private static readonly SolidColorBrush StoppedBrush = new(Color.FromRgb(100, 116, 139));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is HostServiceState state
            ? state switch
            {
                HostServiceState.Ready => ReadyBrush,
                HostServiceState.Paused => PausedBrush,
                HostServiceState.Error => ErrorBrush,
                _ => StoppedBrush
            }
            : StoppedBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class EnumEqualsConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is null || parameter is null)
        {
            return false;
        }

        return string.Equals(value.ToString(), parameter.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is bool isChecked && isChecked && parameter is not null)
        {
            return Enum.Parse(targetType, parameter.ToString()!, ignoreCase: true);
        }

        return Binding.DoNothing;
    }
}
