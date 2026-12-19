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

        return BuildAvaloniaApp(services).StartWithClassicDesktopLifetime(args);
    }

    private static AppBuilder BuildAvaloniaApp(IServiceProvider services) =>
        AppBuilder.Configure(() => new App(services))
            .UseWin32()
            .UseSkia()
            .WithInterFont()
            .LogToTrace();
}
