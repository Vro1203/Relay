using System.Security.Cryptography;
using System.Text;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

public sealed class ModCompatibilityService(IModCompatibilityRepository repository)
    : IModCompatibilityService
{
    private const string NoDataColor = "#4D5A66";
    private const string CompatibleColor = "#009DFF";
    private const string WarningColor = "#FFC52E";
    private const string IncompatibleColor = "#FF4F58";

    public async Task<ModCompatibilityRecord> RefreshAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        IReadOnlyList<ModDependencyCheckRecord>? dependencyChecks,
        ModLoadOrderRecord? loadOrder,
        IReadOnlySet<Guid>? staleIdentityModIds = null,
        ModConflictCheckRecord? conflictCheck = null,
        CancellationToken cancellationToken = default)
    {
        var record = await EvaluateAsync(
            game,
            mods,
            dependencyChecks,
            loadOrder,
            staleIdentityModIds,
            conflictCheck,
            cancellationToken);
        await repository.SaveAsync(game, mods, record, cancellationToken);
        return record;
    }

    public async Task<ModCompatibilityRecord> EvaluateAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        IReadOnlyList<ModDependencyCheckRecord>? dependencyChecks,
        ModLoadOrderRecord? loadOrder,
        IReadOnlySet<Guid>? staleIdentityModIds = null,
        ModConflictCheckRecord? conflictCheck = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(mods);
        if (game.Id == Guid.Empty)
            throw new ArgumentException("Id gry nie może być pusty.", nameof(game));
        if (mods.Any(mod => mod.GameId != game.Id))
            throw new ArgumentException("Wynik kompatybilności może zawierać tylko mody wybranej gry.", nameof(mods));

        var snapshot = await repository.CaptureSnapshotAsync(game, mods, cancellationToken);
        var activeMods = mods.Where(IsActive).ToArray();
        var activeIds = activeMods.Select(mod => mod.Id).ToHashSet();
        var checkRecords = dependencyChecks ?? [];
        var checksByMod = checkRecords
            .GroupBy(record => record.SourceModId)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single());
        var checksAreCurrent = dependencyChecks is not null
            && dependencyChecks.Count == mods.Count
            && checkRecords.All(record =>
                record.GameId == game.Id
                && string.Equals(record.Snapshot, snapshot, StringComparison.Ordinal))
            && checksByMod.Count == mods.Count;
        var orderIsCurrent = loadOrder is not null
            && loadOrder.GameId == game.Id
            && string.Equals(loadOrder.Snapshot, snapshot, StringComparison.Ordinal);
        var predictedIds = orderIsCurrent ? loadOrder!.PredictedModIds.ToHashSet() : [];
        var unorderedIds = orderIsCurrent ? loadOrder!.UnorderedModIds.ToHashSet() : [];
        var orderCoversActiveMods = orderIsCurrent
            && activeMods.All(mod => predictedIds.Contains(mod.Id) || unorderedIds.Contains(mod.Id));
        if (!orderCoversActiveMods || loadOrder?.Status == ModLoadOrderStatus.Unsupported)
            predictedIds.Clear();
        else if (loadOrder!.Status is not (ModLoadOrderStatus.Ordered or ModLoadOrderStatus.NotRequired))
        {
            predictedIds.ExceptWith(unorderedIds);
            predictedIds.ExceptWith(loadOrder.Issues.SelectMany(issue => issue.ModIds));
        }
        var staleIds = staleIdentityModIds ?? new HashSet<Guid>();
        var severeIssues = checksAreCurrent
            ? GetSevereIssues(activeMods, checksByMod)
            : [];
        var confirmedConflictModIds = conflictCheck?.Findings
            .Where(finding =>
                finding.IsActiveConflict
                && finding.State is ModConflictState.FileConflict
                    or ModConflictState.DeclaredConflict)
            .SelectMany(finding => finding.ModIds)
            .Where(activeIds.Contains)
            .ToHashSet() ?? [];
        var potentialConflictModIds = conflictCheck?.Findings
            .Where(finding =>
                finding.IsActiveConflict
                && finding.State == ModConflictState.PotentialConflict)
            .SelectMany(finding => finding.ModIds)
            .Where(activeIds.Contains)
            .ToHashSet() ?? [];

        var positivelyVerified = 0;
        if (activeMods.Length > 0 && checksAreCurrent)
        {
            foreach (var mod in activeMods)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsPositivelyVerified(
                    mod,
                    checksByMod,
                    predictedIds,
                    staleIds)
                    && !confirmedConflictModIds.Contains(mod.Id))
                {
                    positivelyVerified++;
                }
            }
        }

        var currentChecksAvailable = activeMods.Length > 0 && checksAreCurrent;
        var fullyVerified = positivelyVerified == activeMods.Length;
        int? percent = !currentChecksAvailable ? null
            : fullyVerified ? 100
            : Math.Min(99, (int)Math.Round(positivelyVerified * 100d / activeMods.Length, MidpointRounding.AwayFromZero));
        var state = !currentChecksAvailable || activeMods.Length == 0
            ? ModCompatibilityState.NoData
            : severeIssues.Count > 0 || confirmedConflictModIds.Count > 0
                ? ModCompatibilityState.Incompatible
                : fullyVerified
                    ? potentialConflictModIds.Count > 0
                        ? ModCompatibilityState.Warning
                        : ModCompatibilityState.Compatible
                    : ModCompatibilityState.Warning;
        var status = state switch
        {
            ModCompatibilityState.Compatible => "Wszystkie aktywne mody zweryfikowane",
            ModCompatibilityState.Incompatible => "Wykryto poważną niezgodność",
            ModCompatibilityState.Warning => potentialConflictModIds.Count > 0
                ? "Potencjalne konflikty WALKI wymagają ostrzeżenia"
                : GetWarningStatus(
                    activeMods,
                    checksByMod,
                    orderIsCurrent && orderCoversActiveMods,
                    loadOrder),
            _ when activeMods.Length == 0 => "Brak aktywnych modów",
            _ => "BRAK DANYCH"
        };
        var record = new ModCompatibilityRecord
        {
            GameId = game.Id,
            State = state,
            Percent = percent,
            ActiveMods = activeMods.Length,
            PositivelyVerifiedMods = positivelyVerified,
            UnverifiedMods = activeMods.Length - positivelyVerified,
            Status = status,
            ColorHex = state switch
            {
                ModCompatibilityState.Compatible => CompatibleColor,
                ModCompatibilityState.Warning => WarningColor,
                ModCompatibilityState.Incompatible => IncompatibleColor,
                _ => NoDataColor
            },
            SevereIssueSignature = string.Join(
                "|",
                CreateSevereIssueSignature(severeIssues),
                string.Join(
                    ",",
                    confirmedConflictModIds.Order().Select(id => id.ToString("D")))),
            Snapshot = snapshot,
            EvaluatedAt = DateTimeOffset.UtcNow
        };

        var currentSnapshot = await repository.CaptureSnapshotAsync(game, mods, cancellationToken);
        if (!string.Equals(snapshot, currentSnapshot, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Dane gry lub modów zmieniły się podczas obliczania kompatybilności.");
        }

        return record;
    }

    public async Task<ModCompatibilityRecord?> GetCurrentAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(mods);
        var record = await repository.GetAsync(game.Id, cancellationToken);
        if (record is null || record.GameId != game.Id
            || (record.Percent == 100 && record.PositivelyVerifiedMods != record.ActiveMods))
            return null;

        var snapshot = await repository.CaptureSnapshotAsync(game, mods, cancellationToken);
        return string.Equals(record.Snapshot, snapshot, StringComparison.Ordinal)
            ? record
            : null;
    }

    private static bool IsPositivelyVerified(
        Mod mod,
        IReadOnlyDictionary<Guid, ModDependencyCheckRecord> checksByMod,
        IReadOnlySet<Guid> predictedIds,
        IReadOnlySet<Guid> staleIdentityModIds)
    {
        if (staleIdentityModIds.Contains(mod.Id)
            || mod.Identity?.DependencyAnalysis.Status.IsConclusive() != true
            || !checksByMod.TryGetValue(mod.Id, out var check)
            || check.Results.Any(result =>
                result.IsProblem
                || result.Status is not (ModDependencyCheckStatus.Satisfied or ModDependencyCheckStatus.OptionalMissing)
                || result.Status == ModDependencyCheckStatus.OptionalMissing
                    && result.Kind != ModDependencyKind.Optional
                || result.Confidence == ModIdentityConfidence.Unknown))
        {
            return false;
        }

        return !check.CycleModIds.Contains(mod.Id) && predictedIds.Contains(mod.Id);
    }

    private static List<(Guid RootModId, Guid DeclaringModId, string Target, string Declaration)> GetSevereIssues(
        IReadOnlyList<Mod> activeMods,
        IReadOnlyDictionary<Guid, ModDependencyCheckRecord> checksByMod)
    {
        var activeIds = activeMods.Select(mod => mod.Id).ToHashSet();
        return checksByMod.Values
            .Where(record => activeIds.Contains(record.SourceModId))
            .SelectMany(record => record.Results
                .Where(result => result.Kind == ModDependencyKind.Incompatible
                    && result.Status == ModDependencyCheckStatus.Conflict
                    && result.Confidence == ModIdentityConfidence.Confirmed)
                .Select(result => (
                    RootModId: record.SourceModId,
                    DeclaringModId: result.DeclaringModId,
                    Target: result.TargetIdentifier ?? string.Empty,
                    Declaration: result.RawDeclaration)))
            .Distinct()
            .OrderBy(issue => issue.RootModId)
            .ThenBy(issue => issue.DeclaringModId)
            .ThenBy(issue => issue.Target, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string CreateSevereIssueSignature(
        IReadOnlyList<(Guid RootModId, Guid DeclaringModId, string Target, string Declaration)> issues)
    {
        if (issues.Count == 0)
            return string.Empty;

        var value = string.Join(
            "\n",
            issues.Select(issue =>
                $"{issue.RootModId:D}|{issue.DeclaringModId:D}|{issue.Target.ToUpperInvariant()}|{issue.Declaration}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    private static string GetWarningStatus(
        IReadOnlyList<Mod> activeMods,
        IReadOnlyDictionary<Guid, ModDependencyCheckRecord> checksByMod,
        bool orderIsCurrent,
        ModLoadOrderRecord? loadOrder)
    {
        if (activeMods.Any(mod => checksByMod.TryGetValue(mod.Id, out var record)
            && record.Results.Any(result => result.Status is ModDependencyCheckStatus.Missing
                or ModDependencyCheckStatus.Disabled
                or ModDependencyCheckStatus.VersionMismatch
                or ModDependencyCheckStatus.Conflict)))
        {
            return "Wykryto problemy z zależnościami";
        }

        if (orderIsCurrent && loadOrder?.Status is (ModLoadOrderStatus.Invalid
            or ModLoadOrderStatus.Cyclic or ModLoadOrderStatus.Conflicting))
        {
            return "Wykryto problemy z kolejnością ładowania";
        }

        return "Niepełna weryfikacja kompatybilności";
    }

    private static bool IsActive(Mod mod) =>
        string.Equals(mod.Status, "AKTYWNY", StringComparison.OrdinalIgnoreCase);
}
