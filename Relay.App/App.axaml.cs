using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;
using Relay.App.ViewModels;
using Relay.App.Views;
using Relay.App.Services;
using Relay.Core.Interfaces;
using Relay.Infrastructure.Database;

namespace Relay.App;

public sealed partial class App(IServiceProvider services) : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        MainWindowViewModel.EnableAvaloniaUiDispatcher();
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var viewModel = services.GetRequiredService<MainWindowViewModel>();
            var mainWindow = new MainWindow
            {
                DataContext = viewModel
            };
            services.GetRequiredService<AvaloniaFilePickerService>().SetOwner(mainWindow);
            desktop.MainWindow = mainWindow;
            _ = InitializeRelayAsync(viewModel);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private async Task InitializeRelayAsync(MainWindowViewModel viewModel)
    {
        try
        {
            await services.GetRequiredService<IDatabaseInitializer>().InitializeAsync();
            await viewModel.InitializeAsync();
        }
        catch (Exception exception)
        {
            await services.GetRequiredService<IErrorHandler>()
                .HandleAsync(exception, "Application startup");
        }
    }
}
