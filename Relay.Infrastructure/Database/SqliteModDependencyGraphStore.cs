using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Relay.Core.Models;

namespace Relay.Infrastructure.Database;

internal static class SqliteModDependencyGraphStore
{
    private sealed record LegacyIdentityRow(Guid ModId, Guid GameId, string IdentityJson);

    public static async Task SyncSourceAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Mod mod,
        CancellationToken cancellationToken,
        bool onlyIfMissing = false)
    {
        var identity = mod.Identity;
        if (identity is null)
        {
            await using var delete = connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = """
                DELETE FROM ModDependencyGraphSources
                WHERE SourceModId = $sourceModId;
                """;
            delete.Parameters.AddWithValue("$sourceModId", mod.Id.ToString("D"));
            await delete.ExecuteNonQueryAsync(cancellationToken);
            return;
        }

        var analysis = identity.DependencyAnalysis;
        var declarationsJson = JsonSerializer.Serialize(analysis.Declarations);
        var declarationsHash = CalculateSha256(declarationsJson);
        var diagnosticsJson = JsonSerializer.Serialize(analysis.Diagnostics);
        var gameId = mod.GameId.ToString("D");
        var sourceModId = mod.Id.ToString("D");

        if (onlyIfMissing)
        {
            await using var insertMissing = connection.CreateCommand();
            insertMissing.Transaction = transaction;
            insertMissing.CommandText = """
                INSERT OR IGNORE INTO ModDependencyGraphSources
                    (GameId, SourceModId, ContentSha256, AnalysisStatus, AnalyzedAt,
                     DiagnosticsJson, DeclarationsSha256)
                VALUES
                    ($gameId, $sourceModId, $contentSha256, $analysisStatus, $analyzedAt,
                     $diagnosticsJson, $declarationsSha256);
                """;
            AddSourceParameters(
                insertMissing,
                gameId,
                sourceModId,
                identity.ContentSha256,
                analysis.Status,
                analysis.AnalyzedAt,
                diagnosticsJson,
                declarationsHash);
            if (await insertMissing.ExecuteNonQueryAsync(cancellationToken) == 0)
                return;
            await ReplaceDeclarationsAsync(
                connection,
                transaction,
                gameId,
                sourceModId,
                analysis.Declarations,
                cancellationToken);
            return;
        }

        await using (var removeOldGame = connection.CreateCommand())
        {
            removeOldGame.Transaction = transaction;
            removeOldGame.CommandText = """
                DELETE FROM ModDependencyGraphSources
                WHERE SourceModId = $sourceModId AND GameId <> $gameId;
                """;
            removeOldGame.Parameters.AddWithValue("$sourceModId", sourceModId);
            removeOldGame.Parameters.AddWithValue("$gameId", gameId);
            await removeOldGame.ExecuteNonQueryAsync(cancellationToken);
        }

        var previousDeclarationsHash = await ReadDeclarationsHashAsync(
            connection,
            transaction,
            gameId,
            sourceModId,
            cancellationToken);
        var previousCount = await ReadDeclarationCountAsync(
            connection,
            transaction,
            gameId,
            sourceModId,
            cancellationToken);
        var declarationsChanged = !string.Equals(
                previousDeclarationsHash,
                declarationsHash,
                StringComparison.Ordinal)
            || previousCount != analysis.Declarations.Count;

        await using (var upsert = connection.CreateCommand())
        {
            upsert.Transaction = transaction;
            upsert.CommandText = """
                INSERT INTO ModDependencyGraphSources
                    (GameId, SourceModId, ContentSha256, AnalysisStatus, AnalyzedAt,
                     DiagnosticsJson, DeclarationsSha256)
                VALUES
                    ($gameId, $sourceModId, $contentSha256, $analysisStatus, $analyzedAt,
                     $diagnosticsJson, $declarationsSha256)
                ON CONFLICT(GameId, SourceModId) DO UPDATE SET
                    ContentSha256 = excluded.ContentSha256,
                    AnalysisStatus = excluded.AnalysisStatus,
                    AnalyzedAt = excluded.AnalyzedAt,
                    DiagnosticsJson = excluded.DiagnosticsJson,
                    DeclarationsSha256 = excluded.DeclarationsSha256
                WHERE ModDependencyGraphSources.ContentSha256 IS NOT excluded.ContentSha256
                    OR ModDependencyGraphSources.AnalysisStatus IS NOT excluded.AnalysisStatus
                    OR ModDependencyGraphSources.AnalyzedAt IS NOT excluded.AnalyzedAt
                    OR ModDependencyGraphSources.DiagnosticsJson IS NOT excluded.DiagnosticsJson
                    OR ModDependencyGraphSources.DeclarationsSha256 IS NOT excluded.DeclarationsSha256;
                """;
            AddSourceParameters(
                upsert,
                gameId,
                sourceModId,
                identity.ContentSha256,
                analysis.Status,
                analysis.AnalyzedAt,
                diagnosticsJson,
                declarationsHash);
            await upsert.ExecuteNonQueryAsync(cancellationToken);
        }

        if (declarationsChanged)
        {
            await ReplaceDeclarationsAsync(
                connection,
                transaction,
                gameId,
                sourceModId,
                analysis.Declarations,
                cancellationToken);
        }
    }

    public static async Task BackfillMissingSourcesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var rows = new List<LegacyIdentityRow>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT m.Id, m.GameId, m.IdentityJson
                FROM Mods m
                LEFT JOIN ModDependencyGraphSources s
                    ON s.GameId = m.GameId AND s.SourceModId = m.Id
                WHERE m.IdentityJson IS NOT NULL AND s.SourceModId IS NULL
                ORDER BY m.GameId, m.Id;
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new LegacyIdentityRow(
                    Guid.Parse(reader.GetString(0)),
                    Guid.Parse(reader.GetString(1)),
                    reader.GetString(2)));
            }
        }

        if (rows.Count == 0)
            return;

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var identity = JsonSerializer.Deserialize<ModIdentity>(row.IdentityJson)
                ?? throw new JsonException($"Mod {row.ModId:D} ma pusty snapshot IdentityJson.");
            var mod = new Mod
            {
                Id = row.ModId,
                GameId = row.GameId,
                Name = identity.Name ?? "Legacy mod",
                Identity = identity
            };
            await SyncSourceAsync(
                connection,
                (SqliteTransaction)transaction,
                mod,
                cancellationToken,
                onlyIfMissing: true);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<string?> ReadDeclarationsHashAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string gameId,
        string sourceModId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT DeclarationsSha256
            FROM ModDependencyGraphSources
            WHERE GameId = $gameId AND SourceModId = $sourceModId;
            """;
        command.Parameters.AddWithValue("$gameId", gameId);
        command.Parameters.AddWithValue("$sourceModId", sourceModId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task<int> ReadDeclarationCountAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string gameId,
        string sourceModId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT COUNT(*)
            FROM ModDependencyGraphDeclarations
            WHERE GameId = $gameId AND SourceModId = $sourceModId;
            """;
        command.Parameters.AddWithValue("$gameId", gameId);
        command.Parameters.AddWithValue("$sourceModId", sourceModId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    private static async Task ReplaceDeclarationsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string gameId,
        string sourceModId,
        IReadOnlyList<ModDependencyDeclaration> declarations,
        CancellationToken cancellationToken)
    {
        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = """
                DELETE FROM ModDependencyGraphDeclarations
                WHERE GameId = $gameId AND SourceModId = $sourceModId;
                """;
            delete.Parameters.AddWithValue("$gameId", gameId);
            delete.Parameters.AddWithValue("$sourceModId", sourceModId);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        for (var index = 0; index < declarations.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO ModDependencyGraphDeclarations
                    (GameId, SourceModId, DeclarationIndex, DeclarationJson)
                VALUES ($gameId, $sourceModId, $declarationIndex, $declarationJson);
                """;
            insert.Parameters.AddWithValue("$gameId", gameId);
            insert.Parameters.AddWithValue("$sourceModId", sourceModId);
            insert.Parameters.AddWithValue("$declarationIndex", index);
            insert.Parameters.AddWithValue("$declarationJson", JsonSerializer.Serialize(declarations[index]));
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static void AddSourceParameters(
        SqliteCommand command,
        string gameId,
        string sourceModId,
        string contentSha256,
        ModDependencyAnalysisStatus status,
        DateTimeOffset? analyzedAt,
        string diagnosticsJson,
        string declarationsHash)
    {
        command.Parameters.AddWithValue("$gameId", gameId);
        command.Parameters.AddWithValue("$sourceModId", sourceModId);
        command.Parameters.AddWithValue("$contentSha256", contentSha256);
        command.Parameters.AddWithValue("$analysisStatus", status.ToString());
        command.Parameters.AddWithValue("$analyzedAt", analyzedAt?.ToString("O") ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$diagnosticsJson", diagnosticsJson);
        command.Parameters.AddWithValue("$declarationsSha256", declarationsHash);
    }

    private static string CalculateSha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
