using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using System.Diagnostics;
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
            viewModel.BeginStartupInitialization();
            _ = InitializeRelayAsync(viewModel, mainWindow, mainWindow.StartupToken);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private async Task InitializeRelayAsync(
        MainWindowViewModel viewModel,
        MainWindow mainWindow,
        CancellationToken cancellationToken)
    {
        var startupTime = DateTimeOffset.UtcNow;
        var startupTimer = Stopwatch.StartNew();
        using var process = Process.GetCurrentProcess();
        var cpuBefore = process.TotalProcessorTime;
        try
        {
            await Task.Run(async () =>
            {
                if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RELAY_TEST_DATA_ROOT")))
                {
                    var relayLibraryRoot = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "Relay");
                    Directory.CreateDirectory(relayLibraryRoot);
                }
                await services.GetRequiredService<IDatabaseInitializer>().InitializeAsync(cancellationToken);
            }, cancellationToken);
            await viewModel.InitializeAsync(cancellationToken);
            startupTimer.Stop();
            try
            {
                await services.GetRequiredService<IDiagnosticsService>().RecordPerformanceAsync(
                    new Relay.Core.Models.DiagnosticsPerformanceSample
                    {
                        Operation = "RelayStartup",
                        Stage = "DatabaseAndViewModelInitialization",
                        StartedAt = startupTime,
                        DurationMilliseconds = startupTimer.Elapsed.TotalMilliseconds,
                        ProcessCpuMilliseconds = Math.Max(
                            0,
                            (long)(process.TotalProcessorTime - cpuBefore).TotalMilliseconds),
                        WorkingSetBytes = process.WorkingSet64
                    },
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception diagnosticsException)
            {
                await services.GetRequiredService<IOperationLogger>().WriteAsync(
                    "ERROR",
                    $"Failed to persist startup performance diagnostics: {diagnosticsException}",
                    CancellationToken.None);
            }
#if DEBUG
            if (string.Equals(Environment.GetEnvironmentVariable("RELAY_TEST_OPEN_ADD_MODAL"), "1", StringComparison.Ordinal))
                viewModel.OpenAddGameModalCommand.Execute(null);
#endif
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            mainWindow.ShowInitializationError(exception.Message);
            try
            {
                await services.GetRequiredService<IErrorHandler>()
                    .HandleAsync(exception, "Application startup");
            }
            catch (Exception loggingException)
            {
                mainWindow.ShowInitializationError(
                    exception.Message + Environment.NewLine
                    + "Nie udało się zapisać dziennika: " + loggingException.Message);
            }
        }
    }
}
