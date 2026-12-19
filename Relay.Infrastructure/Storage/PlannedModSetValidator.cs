using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

internal static class PlannedModSetValidator
{
    public static bool MatchesPersistedSnapshot(
        Guid gameId,
        IReadOnlyList<Mod> persistedMods,
        IReadOnlyList<Mod> plannedMods)
    {
        if (gameId == Guid.Empty
            || persistedMods.Any(mod => mod.GameId != gameId)
            || plannedMods.Any(mod => mod.GameId != gameId)
            || persistedMods.Count != plannedMods.Count
            || persistedMods.Select(mod => mod.Id).Distinct().Count() != persistedMods.Count
            || plannedMods.Select(mod => mod.Id).Distinct().Count() != plannedMods.Count)
        {
            return false;
        }

        var persistedById = persistedMods.ToDictionary(mod => mod.Id);
        foreach (var planned in plannedMods)
        {
            if (!persistedById.TryGetValue(planned.Id, out var persisted))
                return false;

            var allowedChanges = persisted with
            {
                Version = planned.Version,
                ArchivePath = planned.ArchivePath,
                ArchiveSize = planned.ArchiveSize,
                Format = planned.Format,
                ModType = planned.ModType,
                Status = planned.Status,
                CopiedFilesJson = planned.CopiedFilesJson,
                DeploymentFilesJson = planned.DeploymentFilesJson,
                DeploymentMethod = planned.DeploymentMethod,
                ErrorMessage = planned.ErrorMessage,
                Identity = planned.Identity
            };
            if (allowedChanges != planned)
                return false;
        }

        return true;
    }
}
