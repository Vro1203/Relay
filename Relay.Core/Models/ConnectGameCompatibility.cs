using Relay.Core.Interfaces;

namespace Relay.Core.Models;

public static class ConnectGameCompatibility
{
    public static async Task<string?> GetConfirmedGameMismatchAsync(
        this IConnectService connect, Game game, Mod mod, CancellationToken cancellationToken = default)
    {
        var source = await connect.GetSourceAsync(game.Id, mod.Id, cancellationToken);
        var results = await connect.FindMatchesAsync(new ConnectDetectionInput
        {
            GameId = game.Id,
            ModId = mod.Id,
            GameName = game.Name,
            ModName = mod.Name,
            ArchivePath = mod.ArchivePath,
            Identity = mod.Identity,
            ExistingSource = source
        }, cancellationToken);
        return DescribeConfirmedMismatch(results, game.Name, mod.Name);
    }

    public static string? DescribeConfirmedMismatch(
        IReadOnlyList<ConnectPlatformLookupResult> results, string gameName, string modName)
    {
        var sources = results
            .Where(result => result.Status == ConnectPlatformOperationStatus.Succeeded && !result.IsStale)
            .SelectMany(result => result.Sources)
            .ToArray();
        if (sources.Select(source => $"{source.Platform}|{source.PlatformModId}|{source.PackageId}")
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).Count() > 1)
            return null;
        if (sources.Any(candidate => candidate.HasCompleteGameEvidence
            && candidate.SupportedGameNames.Any(name =>
                string.Equals(name.Trim(), gameName.Trim(), StringComparison.OrdinalIgnoreCase))))
            return null;
        var mismatch = sources
            .FirstOrDefault(candidate => IsConfirmedMismatch(candidate, gameName));
        return mismatch is null ? null
            : $"Niezgodność gry: {modName} jest przeznaczony do {string.Join(", ", mismatch.SupportedGameNames)}, nie do {gameName}. Źródło: {mismatch.Platform}.";
    }

    public static bool IsConfirmedMismatch(ModConnectSource source, string gameName) =>
        source.Platform != ConnectPlatform.Unknown
        && source.Status != ConnectSourceStatus.Manual
        && source.RecognitionMethod == ConnectRecognitionMethod.PlatformApi
        && source.LastVerifiedAt is not null
        && source.HasCompleteGameEvidence
        && source.SupportedGameNames.Count > 0
        && source.SupportedGameNames.All(name => !string.IsNullOrWhiteSpace(name))
        && !string.IsNullOrWhiteSpace(gameName)
        && !source.SupportedGameNames.Any(name =>
            string.Equals(name.Trim(), gameName.Trim(), StringComparison.OrdinalIgnoreCase));
}
