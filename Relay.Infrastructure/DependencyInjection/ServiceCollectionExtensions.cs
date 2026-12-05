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
        services.AddSingleton<SqliteModRepository>();
        services.AddSingleton<IModRepository>(provider => provider.GetRequiredService<SqliteModRepository>());
        services.AddSingleton<IModDependencyGraphRepository>(
            provider => provider.GetRequiredService<SqliteModRepository>());
        services.AddSingleton<IModWarehouseService, ModWarehouseService>();
        services.AddSingleton<IGameBackupService, GameBackupService>();
        services.AddSingleton<IModLibraryService, ModLibraryService>();
        services.AddSingleton<IModDependencyGraphService, ModDependencyGraphService>();
        services.AddSingleton<IModLoadOrderRepository, SqliteModLoadOrderRepository>();
        services.AddSingleton<IModLoadOrderService, ModLoadOrderService>();
        services.AddSingleton<IModCompatibilityRepository, SqliteModCompatibilityRepository>();
        services.AddSingleton<IModCompatibilityService, ModCompatibilityService>();
        services.AddSingleton<IModDependencyCheckService, ModDependencyCheckService>();
        services.AddSingleton<IDependencyNotificationService, DependencyNotificationService>();
        services.AddSingleton<IModLoaderService, ModLoaderService>();
        services.AddSingleton<IModConfigurationService, ModConfigurationService>();
        services.AddSingleton<IGameFolderOpener, GameFolderOpener>();
        services.AddSingleton<IAppSettingsStore, JsonAppSettingsStore>();
        services.AddSingleton<IOperationLogger, FileOperationLogger>();
        services.AddSingleton<IErrorHandler, OperationErrorHandler>();
        services.AddSingleton<IBackgroundTaskRunner, BackgroundTaskRunner>();
        services.AddSingleton<IGameOperationState, GameOperationState>();
        services.AddSingleton<IBackgroundVerificationService, BackgroundVerificationService>();
        services.AddSingleton<IRelayShieldService, RelayShieldService>();
        services.AddSingleton<IModShieldResults, ModShieldResults>();
        services.AddSingleton<ISafeScanService, SafeScanService>();
        services.AddSingleton<IRunningGameDetector, RunningGameDetector>();
        return services;
    }
}
