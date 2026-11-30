using Microsoft.Extensions.DependencyInjection;
using Relay.Core.Interfaces;
using Relay.Core.Services;
using Relay.Infrastructure.Database;
using Relay.Infrastructure.Logging;
using Relay.Infrastructure.Storage;

namespace Relay.Infrastructure.DependencyInjection;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddRelayInfrastructure(this IServiceCollection services)
    {
        services.AddSingleton<AppDataPaths>();
        services.AddSingleton<IAppDataPaths>(provider => provider.GetRequiredService<AppDataPaths>());
        services.AddSingleton<IDatabaseInitializer, SqliteDatabaseInitializer>();
        services.AddSingleton<IGameRepository, SqliteGameRepository>();
        services.AddSingleton<IGameDetectionService, GameDetectionService>();
        services.AddSingleton<IGameCatalog, SteamGameCatalog>();
        services.AddSingleton<IGameIconService, GameIconService>();
        services.AddSingleton<IGameArtworkService, SteamGameArtworkService>();
        services.AddSingleton<IGameEngineDetector, GameEngineDetector>();
        services.AddSingleton<IModRepository, SqliteModRepository>();
        services.AddSingleton<IModWarehouseService, ModWarehouseService>();
        services.AddSingleton<IModLibraryService, ModLibraryService>();
        services.AddSingleton<IGameFolderOpener, GameFolderOpener>();
        services.AddSingleton<IAppSettingsStore, JsonAppSettingsStore>();
        services.AddSingleton<IOperationLogger, FileOperationLogger>();
        services.AddSingleton<IErrorHandler, OperationErrorHandler>();
        services.AddSingleton<IBackgroundTaskRunner, BackgroundTaskRunner>();
        services.AddSingleton<IRelayShieldService, RelayShieldService>();
        services.AddSingleton<IModShieldResults, ModShieldResults>();
        services.AddSingleton<ISafeScanService, SafeScanService>();
        return services;
    }
}
