using System.Windows;
using RemoteDesk.App.Views;
using RemoteDesk.Core.Abstractions;

namespace RemoteDesk.App.Services;

public sealed class WpfHostApprovalService : IHostApprovalService
{
    public async Task<HostApprovalDecision> RequestApprovalAsync(
        HostApprovalRequest request,
        CancellationToken cancellationToken = default)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return new HostApprovalDecision(false, "UI Host tidak tersedia untuk menyetujui koneksi.");
        }

        var tcs = new TaskCompletionSource<HostApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);

        await dispatcher.InvokeAsync(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetResult(new HostApprovalDecision(false, "Permintaan dibatalkan."));
                return;
            }

            var dialog = new HostApprovalDialog(request);

            using var reg = cancellationToken.Register(() =>
            {
                dispatcher.BeginInvoke(() =>
                {
                    if (dialog.IsLoaded)
                    {
                        dialog.Close();
                    }
                });
            });

            dialog.ShowDialog();

            if (dialog.IsApproved)
            {
                tcs.TrySetResult(new HostApprovalDecision(true));
            }
            else if (dialog.TimedOut)
            {
                tcs.TrySetResult(new HostApprovalDecision(false, "Permintaan persetujuan Host habis waktu (timeout)."));
            }
            else
            {
                tcs.TrySetResult(new HostApprovalDecision(false, "Permintaan remote ditolak oleh pengguna Host."));
            }
        });

        return await tcs.Task.ConfigureAwait(false);
    }
}
