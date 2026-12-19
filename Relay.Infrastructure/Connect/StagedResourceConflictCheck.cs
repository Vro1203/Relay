using Microsoft.Data.Sqlite;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.Infrastructure.Database;

namespace Relay.Infrastructure.Connect;

internal static class StagedResourceConflictCheck
{
    public static async Task<IReadOnlyList<ModConflictEdge>> EvaluateAsync(
        IAppDataPaths paths,
        Game game,
        IReadOnlyList<Mod> currentMods,
        Mod stagedMod,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(stagedMod.ArchivePath) || !File.Exists(stagedMod.ArchivePath))
            throw new FileNotFoundException("Brakuje przygotowanego archiwum do podglądu WALKI.", stagedMod.ArchivePath);

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWrite
        }.ToString();
        await using var connection = Relay.Infrastructure.Database.SqliteConnectionFactory.Create(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON;";
        await pragma.ExecuteNonQueryAsync(cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var edges = await SqliteModConflictStore.PreviewStagedResourcesAsync(
            connection, transaction, game.Id, currentMods, stagedMod, cancellationToken);
        await transaction.RollbackAsync(CancellationToken.None);
        return edges;
    }

    public static IReadOnlyList<string> WarningsForActiveMods(
        Guid updatedModId,
        IReadOnlyList<Mod> plannedMods,
        IReadOnlyList<ModConflictEdge> edges)
    {
        var active = plannedMods
            .Where(mod => mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
            .Select(mod => mod.Id)
            .ToHashSet();
        if (!active.Contains(updatedModId))
            return [];

        return edges
            .Where(edge => edge.ModIds.Contains(updatedModId)
                && edge.ModIds.Count(active.Contains) > 1
                && edge.State is not (ModConflictState.NoConflict or ModConflictState.SharedFile))
            .Select(edge => $"Niepewne porównanie zasobów nowej wersji ({edge.Source}): {edge.Reason} "
                + string.Join(", ", edge.ProblemPaths))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }
}
