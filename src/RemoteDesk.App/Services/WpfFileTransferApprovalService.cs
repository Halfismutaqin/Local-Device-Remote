using System.Windows;
using RemoteDesk.App.Views;
using RemoteDesk.Core.Abstractions;

namespace RemoteDesk.App.Services;

public sealed class WpfFileTransferApprovalService : IFileTransferApprovalService
{
    public async Task<FileTransferApprovalDecision> RequestApprovalAsync(
        FileTransferApprovalRequest request,
        CancellationToken cancellationToken = default)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return new FileTransferApprovalDecision(false, "UI penerima tidak tersedia untuk menyetujui transfer file.");
        }

        var tcs = new TaskCompletionSource<FileTransferApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);

        await dispatcher.InvokeAsync(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetResult(new FileTransferApprovalDecision(false, "Permintaan transfer dibatalkan."));
                return;
            }

            var dialog = new FileTransferApprovalDialog(request);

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
                tcs.TrySetResult(new FileTransferApprovalDecision(true));
            }
            else if (dialog.TimedOut)
            {
                tcs.TrySetResult(new FileTransferApprovalDecision(false, "Persetujuan transfer file habis waktu (timeout)."));
            }
            else
            {
                tcs.TrySetResult(new FileTransferApprovalDecision(false, "Transfer file ditolak oleh penerima Host."));
            }
        });

        return await tcs.Task.ConfigureAwait(false);
    }
}
