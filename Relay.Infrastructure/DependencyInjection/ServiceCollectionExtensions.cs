using Microsoft.Extensions.DependencyInjection;
using Relay.Core.Interfaces;
using Relay.Core.Services;
using Relay.Infrastructure.Connect;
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
        services.AddSingleton<IModInstallTransactionCommitter>(
            provider => provider.GetRequiredService<SqliteModRepository>());
        services.AddSingleton<IModConnectSourceRepository>(
            provider => provider.GetRequiredService<SqliteModRepository>());
        services.AddSingleton<IModUpdateDetectionRepository, SqliteModUpdateRepository>();
        services.AddSingleton<IModUpdateTransactionRepository, SqliteModUpdateTransactionRepository>();
        services.AddSingleton<IModDependencyGraphRepository>(
            provider => provider.GetRequiredService<SqliteModRepository>());
        services.AddSingleton(provider =>
            ConnectApiClient.CreateDefault());
        services.AddSingleton<IConnectCredentialProvider, WindowsConnectCredentialProvider>();
        services.AddSingleton<IConnectPlatformAdapter, NexusModsConnectAdapter>();
        services.AddSingleton<IConnectPlatformAdapter, ThunderstoreConnectAdapter>();
        services.AddSingleton<IConnectPlatformAdapter, ModIoConnectAdapter>();
        services.AddSingleton<ConnectService>();
        services.AddSingleton<IConnectService>(provider => provider.GetRequiredService<ConnectService>());
        services.AddSingleton<IGameMismatchEvidence>(provider => provider.GetRequiredService<ConnectService>());
        services.AddSingleton<ISmartDependencyFinder, SmartDependencyFinder>();
        services.AddSingleton<IModUpdateDownloadService, ModUpdateDownloadService>();
        services.AddSingleton<IModUpdateDetectionService, ModUpdateDetectionService>();
        services.AddSingleton<IModUpdateApplyService, ModUpdateApplyService>();
        services.AddSingleton<IModWarehouseService, ModWarehouseService>();
        services.AddSingleton<IGameBackupService, GameBackupService>();
        services.AddSingleton<IModLibraryService, ModLibraryService>();
        services.AddSingleton<IModDependencyGraphService, ModDependencyGraphService>();
        services.AddSingleton<IModLoadOrderRepository, SqliteModLoadOrderRepository>();
        services.AddSingleton<IModLoadOrderService, ModLoadOrderService>();
        services.AddSingleton<IModCompatibilityRepository, SqliteModCompatibilityRepository>();
        services.AddSingleton<IModCompatibilityService, ModCompatibilityService>();
        services.AddSingleton<IModConflictService, ModConflictService>();
        services.AddSingleton<IModConflictCheckService, ModConflictCheckService>();
        services.AddSingleton<IModDependencyCheckService, ModDependencyCheckService>();
        services.AddSingleton<IDependencyNotificationService, DependencyNotificationService>();
        services.AddSingleton<IModLoaderService, ModLoaderService>();
        services.AddSingleton<IModConfigurationService, ModConfigurationService>();
        services.AddSingleton<IBagRepository, SqliteBagRepository>();
        services.AddSingleton<IBagService, BagService>();
        services.AddSingleton<IGameFolderOpener, GameFolderOpener>();
        services.AddSingleton<IAppSettingsStore, JsonAppSettingsStore>();
        services.AddSingleton<IOperationLogger, FileOperationLogger>();
        services.AddSingleton<IErrorHandler, OperationErrorHandler>();
        services.AddSingleton<IBackgroundTaskRunner, BackgroundTaskRunner>();
        services.AddSingleton<IGameOperationState, GameOperationState>();
        services.AddSingleton<IDiagnosticsService, DiagnosticsService>();
        services.AddSingleton<ISmartRepairService, SmartRepairService>();
        services.AddSingleton<IBackgroundVerificationService, BackgroundVerificationService>();
        services.AddSingleton<IRelayShieldService, RelayShieldService>();
        services.AddSingleton<IModShieldResults, ModShieldResults>();
        services.AddSingleton<ISafeScanService, SafeScanService>();
        services.AddSingleton<IRunningGameDetector, RunningGameDetector>();
        return services;
    }
}
