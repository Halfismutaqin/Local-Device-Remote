using Microsoft.Extensions.DependencyInjection;
using RemoteDesk.Core.Abstractions;
using RemoteDesk.Core.Configuration;
using RemoteDesk.Data.Repositories;

namespace RemoteDesk.Data;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddRemoteDeskData(this IServiceCollection services, RemoteDeskOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        services.AddSingleton(new SqliteConnectionFactory(options.DatabasePath));
        services.AddSingleton<IDatabaseInitializer, SqliteDatabaseInitializer>();
        services.AddSingleton<IDeviceRepository, SqliteDeviceRepository>();
        services.AddSingleton<IConnectionHistoryRepository, SqliteConnectionHistoryRepository>();
        services.AddSingleton<ISettingsRepository, SqliteSettingsRepository>();
        services.AddSingleton<IActivityLogRepository, SqliteActivityLogRepository>();

        return services;
    }
}
