using CommunityToolkit.Mvvm.ComponentModel;
using RemoteDesk.Core.Models;

namespace RemoteDesk.App.ViewModels;

public sealed partial class DeviceItemViewModel : ObservableObject
{
    public DeviceItemViewModel(DeviceInfo model)
    {
        Id = model.Id;
        DeviceName = model.DeviceName;
        IpAddress = model.IpAddress;
        Port = model.Port;
        OsVersion = model.OsVersion;
        Status = model.Status;
        IsFavorite = model.IsFavorite;
        IsManuallyAdded = model.IsManuallyAdded;
        LastSeenUtc = model.LastSeenUtc;
        LatencyMs = model.LatencyMs;
    }

    public string Id { get; }

    [ObservableProperty]
    private string _deviceName;

    [ObservableProperty]
    private string _ipAddress;

    [ObservableProperty]
    private int _port;

    [ObservableProperty]
    private string _osVersion;

    [ObservableProperty]
    private DeviceStatus _status;

    [ObservableProperty]
    private bool _isFavorite;

    [ObservableProperty]
    private bool _isManuallyAdded;

    [ObservableProperty]
    private DateTimeOffset _lastSeenUtc;

    [ObservableProperty]
    private int? _latencyMs;

    public string EndpointDisplay => $"{IpAddress}:{Port}";

    public string LastSeenLocalDisplay => LastSeenUtc.ToLocalTime().ToString("dd MMM yyyy HH:mm");

    public string LatencyDisplay => LatencyMs.HasValue ? $"{LatencyMs.Value} ms" : "—";

    public DeviceInfo ToModel() => new()
    {
        Id = Id,
        DeviceName = DeviceName,
        IpAddress = IpAddress,
        Port = Port,
        OsVersion = OsVersion,
        Status = Status,
        IsFavorite = IsFavorite,
        IsManuallyAdded = IsManuallyAdded,
        LastSeenUtc = LastSeenUtc,
        LatencyMs = LatencyMs
    };
}
