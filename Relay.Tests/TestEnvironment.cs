using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Relay.Tests;

internal static class TestEnvironment
{
    internal static readonly string RootDirectory =
        Path.Combine(Path.GetTempPath(), "RelayTests", Guid.NewGuid().ToString("N"));

    [ModuleInitializer]
    internal static void Initialize()
    {
        Cleanup();
        Directory.CreateDirectory(RootDirectory);
        Environment.SetEnvironmentVariable("RELAY_TEST_DATA_ROOT", RootDirectory);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Cleanup();
    }

    private static void Cleanup()
    {
        if (!Directory.Exists(RootDirectory))
            return;

        try
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(RootDirectory, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
