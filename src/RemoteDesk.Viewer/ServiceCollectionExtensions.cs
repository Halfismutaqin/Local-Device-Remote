using Microsoft.Extensions.DependencyInjection;
using RemoteDesk.Core.Abstractions;

namespace RemoteDesk.Viewer;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddRemoteDeskViewer(this IServiceCollection services)
    {
        services.AddSingleton<IViewerSessionManager, ViewerSessionManager>();
        return services;
    }
}
