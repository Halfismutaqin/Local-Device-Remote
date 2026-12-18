using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Models;

namespace RemoteDesk.App.ViewModels;

public sealed class ActiveSessionRowViewModel
{
    public ActiveSessionRowViewModel(ActiveSessionInfo info)
    {
        SessionId = info.SessionId;
        RemoteDeviceName = info.RemoteDeviceName;
        RemoteIpAddress = info.RemoteIpAddress;
        RemotePort = info.RemotePort;
        Direction = info.Direction;
        ConnectedAtUtc = info.ConnectedAtUtc;
        RemoteUserName = string.IsNullOrWhiteSpace(info.RemoteUserName) ? "—" : info.RemoteUserName;
        LatencyMs = info.LatencyMs;
        StatusText = info.StatusText;
        SecurityProtocol = info.SecurityProtocol;
        AuthMethod = info.AuthMethod;
    }

    public string SessionId { get; }
    public string RemoteDeviceName { get; }
    public string RemoteIpAddress { get; }
    public int RemotePort { get; }
    public SessionDirection Direction { get; }
    public DateTimeOffset ConnectedAtUtc { get; }
    public string RemoteUserName { get; }
    public int? LatencyMs { get; }
    public string StatusText { get; }
    public string SecurityProtocol { get; }
    public string AuthMethod { get; }

    public string EndpointDisplay => $"{RemoteIpAddress}:{RemotePort}";
    public string DirectionLabel => Direction == SessionDirection.OutgoingViewer ? "Outgoing (Viewer)" : "Incoming (Host)";
    public string SecurityDisplay => $"{SecurityProtocol} ({AuthMethod})";
    public string LatencyDisplay => LatencyMs.HasValue ? $"{LatencyMs.Value} ms" : "—";
    public string ConnectedSinceDisplay => ConnectedAtUtc.ToLocalTime().ToString("HH:mm:ss");
    public bool IsOutgoingViewer => Direction == SessionDirection.OutgoingViewer;
    public ActiveSessionInfo SourceInfo => new(SessionId, RemoteDeviceName, RemoteIpAddress, RemotePort, Direction, ConnectedAtUtc, RemoteUserName, LatencyMs, StatusText, SecurityProtocol, AuthMethod);
}

public sealed partial class RemoteSessionsViewModel : ObservableObject
{
    private readonly IViewerSessionManager _viewerSessionManager;
    private readonly IHostService _hostService;
    private readonly Services.IRemoteSessionWindowService _windowService;

    public RemoteSessionsViewModel(
        IViewerSessionManager viewerSessionManager,
        IHostService hostService,
        Services.IRemoteSessionWindowService windowService)
    {
        _viewerSessionManager = viewerSessionManager;
        _hostService = hostService;
        _windowService = windowService;

        ActiveSessions = new ObservableCollection<ActiveSessionRowViewModel>();

        _viewerSessionManager.ActiveSessionsChanged += (_, _) => RunOnUiThread(ReloadSessions);
        _viewerSessionManager.SessionDisconnected += (_, e) => RunOnUiThread(() =>
        {
            StatusBanner = $"Sesi dengan {e.RemoteDeviceName} ({e.RemoteIpAddress}) ditutup: {e.Reason}";
            ReloadSessions();
        });
        _hostService.IncomingSessionsChanged += (_, _) => RunOnUiThread(ReloadSessions);
        _hostService.StateChanged += (_, _) => RunOnUiThread(ReloadSessions);

        ReloadSessions();
    }

    public ObservableCollection<ActiveSessionRowViewModel> ActiveSessions { get; }

    [ObservableProperty]
    private bool _hasNoActiveSessions = true;

    [ObservableProperty]
    private string _hostSummary = string.Empty;

    [ObservableProperty]
    private int _outgoingCount;

    [ObservableProperty]
    private int _incomingCount;

    [ObservableProperty]
    private string _statusBanner = string.Empty;

    public void ReloadSessions()
    {
        var viewerSessions = _viewerSessionManager.ActiveSessions;
        var hostSessions = _hostService.IncomingSessions;

        OutgoingCount = viewerSessions.Count;
        IncomingCount = hostSessions.Count;

        var combined = viewerSessions
            .Concat(hostSessions)
            .OrderByDescending(s => s.ConnectedAtUtc)
            .Select(s => new ActiveSessionRowViewModel(s))
            .ToList();

        ActiveSessions.Clear();
        foreach (var item in combined)
        {
            ActiveSessions.Add(item);
        }

        HasNoActiveSessions = ActiveSessions.Count == 0;
        HostSummary = _hostService.StatusMessage;
    }

    [RelayCommand]
    private void OpenViewerWindow(ActiveSessionRowViewModel? session)
    {
        if (session is null || !session.IsOutgoingViewer)
        {
            return;
        }

        _windowService.OpenOrActivateSessionWindow(session.SourceInfo);
    }

    [RelayCommand]
    private async Task DisconnectSessionAsync(ActiveSessionRowViewModel? session)
    {
        if (session is null)
        {
            return;
        }

        if (session.Direction == SessionDirection.OutgoingViewer)
        {
            await _viewerSessionManager.DisconnectAsync(session.SessionId);
        }
        else
        {
            await _hostService.DisconnectIncomingSessionAsync(session.SessionId);
        }

        StatusBanner = $"Sesi dengan {session.RemoteDeviceName} ({session.RemoteIpAddress}) telah diputus.";
        ReloadSessions();
    }

    [RelayCommand]
    private async Task DisconnectAllAsync()
    {
        await _viewerSessionManager.DisconnectAllAsync();
        await _hostService.DisconnectAllIncomingAsync();
        StatusBanner = "Seluruh sesi aktif (Viewer & Host) telah diputus.";
        ReloadSessions();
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
