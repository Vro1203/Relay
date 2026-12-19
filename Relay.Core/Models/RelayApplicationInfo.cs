using System.Reflection;

namespace Relay.Core.Models;

public static class RelayApplicationInfo
{
    private static readonly Assembly ApplicationAssembly = typeof(RelayApplicationInfo).Assembly;

    public static string Version =>
        ApplicationAssembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? ApplicationAssembly.GetName().Version?.ToString()
        ?? "Unknown";

    public static string BuildConfiguration =>
        ApplicationAssembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration
        ?? "Unknown";
}
