namespace Relay.Core.Models;

public static class ConnectOfficialPageValidator
{
    public static bool TryValidate(
        ConnectPlatform platform,
        string? gameId,
        string? modId,
        string? packageId,
        string? pageUrl,
        out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(pageUrl)
            || pageUrl.Any(character => char.IsControl(character) || char.IsWhiteSpace(character) || character == '\\')
            || !Uri.TryCreate(pageUrl, UriKind.Absolute, out var candidate)
            || candidate.Scheme != Uri.UriSchemeHttps
            || !candidate.IsDefaultPort
            || !string.IsNullOrEmpty(candidate.UserInfo)
            || !string.IsNullOrEmpty(candidate.Query)
            || !string.IsNullOrEmpty(candidate.Fragment))
            return false;

        var host = candidate.IdnHost;
        if (candidate.AbsolutePath.Contains("//", StringComparison.Ordinal))
            return false;
        var parts = candidate.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.UnescapeDataString).ToArray();
        if (parts.Any(part => !IsIdentifier(part)))
            return false;

        bool matches = platform switch
        {
            ConnectPlatform.NexusMods =>
                IsHost(host, "nexusmods.com")
                && IsIdentifier(gameId) && IsNumeric(modId)
                && (parts.Length == 3 && Equal(parts[0], gameId)
                    && Equal(parts[1], "mods") && Equal(parts[2], modId)
                    || parts.Length == 4 && Equal(parts[0], "games")
                    && Equal(parts[1], gameId) && Equal(parts[2], "mods") && Equal(parts[3], modId)),
            ConnectPlatform.Thunderstore =>
                IsHost(host, "thunderstore.io")
                && IsIdentifier(packageId ?? modId)
                && (string.IsNullOrWhiteSpace(packageId) || string.IsNullOrWhiteSpace(modId)
                    || Equal(packageId, modId))
                && (parts.Length == 3 && (Equal(parts[0], "p") || Equal(parts[0], "package"))
                    && IsPackagePart(parts[1]) && IsPackagePart(parts[2])
                    && Equal(parts[1] + "-" + parts[2], packageId ?? modId)
                    || parts.Length == 5 && Equal(parts[0], "c")
                    && Equal(parts[1], gameId) && Equal(parts[2], "p")
                    && IsPackagePart(parts[3]) && IsPackagePart(parts[4])
                    && Equal(parts[3] + "-" + parts[4], packageId ?? modId)),
            ConnectPlatform.ModIo =>
                IsHost(host, "mod.io") && IsIdentifier(gameId) && IsIdentifier(modId)
                && parts.Length == 4 && Equal(parts[0], "g") && Equal(parts[1], gameId)
                && Equal(parts[2], "m") && Equal(parts[3], modId),
            _ => false
        };
        if (matches)
            uri = candidate;
        return matches;
    }

    private static bool IsHost(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase)
        || host.Equals("www." + domain, StringComparison.OrdinalIgnoreCase);

    private static bool IsIdentifier(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static bool IsNumeric(string? value) =>
        !string.IsNullOrEmpty(value) && value.All(char.IsAsciiDigit);

    private static bool IsPackagePart(string value) =>
        value.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');

    private static bool Equal(string? first, string? second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
}
