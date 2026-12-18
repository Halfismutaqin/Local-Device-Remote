using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Host.Capture;
using RemoteDesk.Host.Clipboard;
using RemoteDesk.Host.FileTransfer;
using RemoteDesk.Host.Input;

namespace RemoteDesk.Host;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddRemoteDeskHost(this IServiceCollection services)
    {
        services.AddSingleton<IScreenCaptureFactory, ScreenCaptureFactory>();
        services.AddSingleton<IInputInjector, Win32InputInjector>();
        services.AddSingleton<IActiveTargetDirectoryResolver, WindowsActiveTargetDirectoryResolver>();
        services.AddSingleton<IClipboardProvider, WindowsClipboardProvider>();
        services.AddSingleton<HostBackgroundService>(sp => new HostBackgroundService(
            sp.GetRequiredService<RemoteDesk.Core.Configuration.RemoteDeskOptions>(),
            sp.GetRequiredService<INetworkInterfaceService>(),
            sp.GetRequiredService<IConnectionHistoryRepository>(),
            sp.GetRequiredService<IScreenCaptureFactory>(),
            sp.GetRequiredService<IInputInjector>(),
            sp.GetRequiredService<RemoteDesk.Network.Security.INodeCertificateProvider>(),
            sp.GetRequiredService<IHostApprovalService>(),
            sp.GetRequiredService<IFileTransferApprovalService>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<HostBackgroundService>>(),
            bindAddress: null,
            targetDirectoryResolver: sp.GetRequiredService<IActiveTargetDirectoryResolver>(),
            clipboardProvider: sp.GetRequiredService<IClipboardProvider>(),
            activityLogRepository: sp.GetService<IActivityLogRepository>()));
        services.AddSingleton<IHostService>(sp => sp.GetRequiredService<HostBackgroundService>());
        services.AddHostedService(sp => sp.GetRequiredService<HostBackgroundService>());
        return services;
    }
}
