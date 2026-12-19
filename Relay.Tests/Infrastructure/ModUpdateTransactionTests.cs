using Microsoft.Data.Sqlite;
using Relay.Core.Models;
using Relay.Infrastructure.Database;
using Relay.Infrastructure.Storage;
using Xunit;

namespace Relay.Tests.Infrastructure;

public sealed class ModUpdateTransactionTests
{
    [Fact]
    public async Task TransactionJournalPersistsPendingAndCompletedStatesAcrossRepositoryInstances()
    {
        var root = Path.Combine(Path.GetTempPath(), "Relay-UpdateJournal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var repository = new SqliteModUpdateTransactionRepository(paths);
            var gameId = Guid.NewGuid();
            var modId = Guid.NewGuid();
            var transaction = new ModUpdateTransaction
            {
                Id = Guid.NewGuid(),
                GameId = gameId,
                ModId = modId,
                ModName = "Test mod",
                State = ModUpdateTransactionState.Prepared,
                BackupDirectory = Path.Combine(root, "backup"),
                OldModJson = "{\"Version\":\"1.0\"}",
                OldSourceJson = "{\"Platform\":\"Thunderstore\"}",
                OldArchivePath = Path.Combine(root, "old.zip"),
                OldArchiveSha256 = new string('a', 64),
                WasActive = true,
                StartedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };

            await repository.SaveAsync(transaction);

            var restartedRepository = new SqliteModUpdateTransactionRepository(new AppDataPaths(root));
            var pending = Assert.Single(await restartedRepository.GetPendingAsync());
            Assert.Equal(transaction.Id, pending.Id);
            Assert.Equal(transaction.GameId, pending.GameId);
            Assert.Equal(transaction.OldModJson, pending.OldModJson);
            Assert.Equal(transaction.OldSourceJson, pending.OldSourceJson);
            Assert.True(pending.WasActive);

            await restartedRepository.SaveAsync(pending with
            {
                State = ModUpdateTransactionState.Completed,
                UpdatedAt = DateTimeOffset.UtcNow
            });

            Assert.Empty(await repository.GetPendingAsync());
            var completed = Assert.IsType<ModUpdateTransaction>(
                await repository.GetLatestCompletedAsync(gameId, modId));
            Assert.Equal(transaction.Id, completed.Id);
            Assert.Null(await repository.GetLatestCompletedAsync(Guid.NewGuid(), modId));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }
}
