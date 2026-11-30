using Avalonia;
using Microsoft.Extensions.DependencyInjection;
using Relay.App.ViewModels;
using Relay.App.Views;
using Relay.Core.Interfaces;
using Relay.Infrastructure.DependencyInjection;
using Relay.App.Services;

namespace Relay.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var serviceCollection = new ServiceCollection()
            .AddRelayInfrastructure()
            .AddSingleton<AvaloniaFilePickerService>()
            .AddSingleton<IFilePickerService>(provider => provider.GetRequiredService<AvaloniaFilePickerService>())
            .AddSingleton<MainWindowViewModel>();

#if DEBUG
        var testDataRoot = Environment.GetEnvironmentVariable("RELAY_TEST_APPDATA_ROOT");
        if (!string.IsNullOrWhiteSpace(testDataRoot))
        {
            var testPaths = new Relay.Infrastructure.Storage.AppDataPaths(testDataRoot);
            serviceCollection.AddSingleton(testPaths);
            serviceCollection.AddSingleton<IAppDataPaths>(testPaths);
        }
#endif

        var services = serviceCollection.BuildServiceProvider();

        var paths = services.GetRequiredService<Relay.Infrastructure.Storage.AppDataPaths>();
        paths.EnsureDirectories();
        var relayLibraryRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Relay");
        Directory.CreateDirectory(relayLibraryRoot);

        return BuildAvaloniaApp(services).StartWithClassicDesktopLifetime(args);
    }

    private static async Task InitializeAsync(IServiceProvider services)
    {
        try
        {
            await services.GetRequiredService<IDatabaseInitializer>().InitializeAsync();
            var viewModel = services.GetRequiredService<MainWindowViewModel>();
            await viewModel.InitializeAsync();
#if DEBUG
            if (string.Equals(
                    Environment.GetEnvironmentVariable("RELAY_TEST_OPEN_ADD_MODAL"),
                    "1",
                    StringComparison.Ordinal))
            {
                viewModel.OpenAddGameModalCommand.Execute(null);
            }
#endif
        }
        catch (Exception exception)
        {
            await services.GetRequiredService<IErrorHandler>()
                .HandleAsync(exception, "Application startup");
            throw;
        }
    }

    private static AppBuilder BuildAvaloniaApp(IServiceProvider services) =>
        AppBuilder.Configure(() => new App(services))
            .UseWin32()
            .UseSkia()
            .WithInterFont()
            .LogToTrace();
}
