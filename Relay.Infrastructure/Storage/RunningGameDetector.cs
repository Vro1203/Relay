using System.ComponentModel;
using System.Diagnostics;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

public sealed class RunningGameDetector : IRunningGameDetector
{
    public Task<bool> IsRunningAsync(Game game, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(() => IsRunning(game, cancellationToken), cancellationToken);
    }

    private static bool IsRunning(Game game, CancellationToken cancellationToken)
    {
        var candidateNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(game.ExecutablePath))
            candidateNames.Add(Path.GetFileNameWithoutExtension(game.ExecutablePath));

        if (Directory.Exists(game.InstallPath))
        {
            foreach (var executable in Directory.EnumerateFiles(
                         game.InstallPath,
                         "*.exe",
                         SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileNameWithoutExtension(executable);
                if (name.Equals("CrashReportClient", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("crashpad_", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("CrashReporter", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                candidateNames.Add(name);
            }
        }

        foreach (var process in Process.GetProcesses())
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (candidateNames.Contains(process.ProcessName))
                    return true;

                var modulePath = process.MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(modulePath)
                    && modulePath.StartsWith(game.InstallPath, StringComparison.OrdinalIgnoreCase))
                {
                    var moduleName = Path.GetFileNameWithoutExtension(modulePath);
                    if (candidateNames.Contains(moduleName))
                        return true;
                }
            }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            finally
            {
                process.Dispose();
            }
        }
        return false;
    }
}
