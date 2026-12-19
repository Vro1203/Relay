using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Connect;

public sealed class SmartDependencyFinder(IConnectService connect) : ISmartDependencyFinder
{
    public async Task<IReadOnlyList<SmartDependencyMatch>> FindAsync(
        ModDependencyCheckResult result,
        string? gameName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        var target = result.TargetIdentifier;
        if (string.IsNullOrWhiteSpace(target)
            || result.TargetKind is ModDependencyTargetKind.Assembly
                or ModDependencyTargetKind.Loader
                or ModDependencyTargetKind.Game
                or ModDependencyTargetKind.Runtime
                or ModDependencyTargetKind.Platform)
        {
            return [];
        }

        var platformResults = await connect.FindDependencyMatchesAsync(
            result,
            target,
            gameName,
            cancellationToken);
        var matches = new List<SmartDependencyMatch>();
        foreach (var lookup in platformResults)
        {
            foreach (var source in lookup.Sources)
            {
                if (!lookup.IsStale && lookup.Status == ConnectPlatformOperationStatus.Succeeded
                    && ConnectGameCompatibility.IsConfirmedMismatch(source, gameName ?? string.Empty))
                {
                    matches.Add(new SmartDependencyMatch
                    {
                        Name = source.Name ?? target,
                        Platform = source.Platform,
                        RequiredVersion = result.RequiredVersion,
                        RecognitionStatus = SmartDependencyRecognitionStatus.SourceUnavailable,
                        Diagnostic = $"Pakiet jest przeznaczony do innej gry: {string.Join(", ", source.SupportedGameNames)}."
                    });
                    continue;
                }
                var officialUrl = ConnectOfficialPageValidator.TryValidate(
                    source.Platform, source.PlatformGameId, source.PlatformModId,
                    source.PackageId, source.ModPageUrl, out _)
                    ? source.ModPageUrl
                    : null;

                var recognition = source.Status switch
                {
                    ConnectSourceStatus.Confirmed => SmartDependencyRecognitionStatus.Confirmed,
                    ConnectSourceStatus.Potential => SmartDependencyRecognitionStatus.Potential,
                    _ => SmartDependencyRecognitionStatus.Unknown
                };
                if (officialUrl is null)
                    recognition = SmartDependencyRecognitionStatus.SourceUnavailable;
                else if (lookup.IsStale || lookup.Platform != source.Platform
                    || lookup.Status != ConnectPlatformOperationStatus.Succeeded)
                    recognition = SmartDependencyRecognitionStatus.Potential;
                else if (lookup.Status is ConnectPlatformOperationStatus.Succeeded
                    && recognition == SmartDependencyRecognitionStatus.Unknown)
                    recognition = SmartDependencyRecognitionStatus.Potential;

                var compatible = FindCompatibleVersion(source, result);
                matches.Add(new SmartDependencyMatch
                {
                    Name = source.Name ?? target,
                    Author = source.Author,
                    Platform = source.Platform,
                    RequiredVersion = result.RequiredVersion,
                    CompatibleVersion = compatible?.Version,
                    ReleaseDate = compatible?.PublishedAt
                        ?? (string.IsNullOrWhiteSpace(compatible?.FileId) ? null : source.Files
                            .Where(file => string.Equals(file.Id, compatible.FileId, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(file.Version, compatible.Version, StringComparison.OrdinalIgnoreCase))
                            .Select(file => file.CreatedAt)
                            .FirstOrDefault(date => date is not null)),
                    OfficialPageUrl = recognition == SmartDependencyRecognitionStatus.Confirmed
                        ? officialUrl
                        : null,
                    RecognitionStatus = recognition,
                    PlatformModId = source.PlatformModId,
                    PlatformGameId = source.PlatformGameId,
                    PackageId = source.PackageId,
                    Diagnostic = compatible is null
                        ? "Nie znaleziono potwierdzonej kompatybilnej wersji."
                        : lookup.Diagnostic
                });
            }

            if (lookup.Sources.Count == 0)
            {
                var status = lookup.Status switch
                {
                    ConnectPlatformOperationStatus.Offline
                        or ConnectPlatformOperationStatus.ConnectionFailed
                        or ConnectPlatformOperationStatus.TimedOut
                        or ConnectPlatformOperationStatus.AuthenticationRequired
                        or ConnectPlatformOperationStatus.AccessDenied
                        or ConnectPlatformOperationStatus.RateLimited
                        => SmartDependencyRecognitionStatus.LookupFailed,
                    ConnectPlatformOperationStatus.NotFound
                        or ConnectPlatformOperationStatus.InsufficientEvidence
                        => SmartDependencyRecognitionStatus.SourceUnavailable,
                    _ => SmartDependencyRecognitionStatus.Unknown
                };
                matches.Add(new SmartDependencyMatch
                {
                    Name = target,
                    Platform = lookup.Platform,
                    RequiredVersion = result.RequiredVersion,
                    RecognitionStatus = status,
                    Diagnostic = lookup.Diagnostic
                });
            }
        }
        return matches
            .DistinctBy(match =>
                $"{match.Platform}|{match.PlatformModId}|{match.OfficialPageUrl}|{match.Name}",
                StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static ConnectRemoteVersion? FindCompatibleVersion(
        ModConnectSource source,
        ModDependencyCheckResult result)
    {
        if (source.AvailableVersions.Count == 0)
            return null;

        if (result.VersionConstraintKind == ModDependencyVersionConstraintKind.Exact
            && !string.IsNullOrWhiteSpace(result.RequiredVersion))
        {
            return source.AvailableVersions.FirstOrDefault(version =>
                version.IsActive != false && version.IsDeprecated != true
                && string.Equals(
                    version.Version,
                    result.RequiredVersion,
                    StringComparison.OrdinalIgnoreCase));
        }

        if (result.VersionConstraintKind == ModDependencyVersionConstraintKind.Minimum
            && !string.IsNullOrWhiteSpace(result.RequiredVersion))
        {
            if (TryParseVersion(result.RequiredVersion, out var required))
            {
                return source.AvailableVersions
                    .Where(version => version.IsActive != false && version.IsDeprecated != true
                        && TryParseVersion(version.Version, out var candidate)
                        && candidate.CompareTo(required) >= 0)
                    .OrderBy(version => version.PublishedAt ?? DateTimeOffset.MaxValue)
                    .FirstOrDefault();
            }
        }
        return null;
    }

    private static bool TryParseVersion(string? value, out Version version)
    {
        version = new Version();
        if (string.IsNullOrWhiteSpace(value))
            return false;
        var text = value.Trim().TrimStart('v', 'V');
        return Version.TryParse(text, out version!);
    }

}
