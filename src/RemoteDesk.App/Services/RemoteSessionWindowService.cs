using System.Collections.Concurrent;
using System.Windows;
using RemoteDesk.App.Views;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Models;

namespace RemoteDesk.App.Services;

public sealed class RemoteSessionWindowService : IRemoteSessionWindowService
{
    private readonly IViewerSessionManager _viewerSessionManager;
    private readonly ConcurrentDictionary<string, RemoteSessionWindow> _openWindows = new(StringComparer.Ordinal);

    public RemoteSessionWindowService(IViewerSessionManager viewerSessionManager)
    {
        _viewerSessionManager = viewerSessionManager;
    }

    public void OpenOrActivateSessionWindow(ActiveSessionInfo session)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return;
        }

        void ShowOnUi()
        {
            if (_openWindows.TryGetValue(session.SessionId, out var existing))
            {
                if (existing.WindowState == WindowState.Minimized)
                {
                    existing.WindowState = WindowState.Normal;
                }

                existing.Activate();
                return;
            }

            var window = new RemoteSessionWindow(_viewerSessionManager, session);
            _openWindows[session.SessionId] = window;
            window.Closed += (_, _) => _openWindows.TryRemove(session.SessionId, out _);
            window.Show();
        }

        if (dispatcher.CheckAccess())
        {
            ShowOnUi();
        }
        else
        {
            dispatcher.BeginInvoke(ShowOnUi);
        }
    }
}
