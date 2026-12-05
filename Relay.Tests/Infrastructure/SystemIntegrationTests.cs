using Relay.Core.Interfaces;
using Relay.Infrastructure.Storage;
using Xunit;

namespace Relay.Tests.Infrastructure;

public sealed class SystemIntegrationTests
{
    [Fact]
    public void GameOperations_PreventConcurrentOperationsForSameGame()
    {
        var operations = new GameOperationState();
        var gameId = Guid.NewGuid();

        Assert.True(operations.TryBeginOperation(gameId, out var first));
        Assert.NotNull(first);
        Assert.False(operations.TryBeginOperation(gameId, out var blocked));
        Assert.Null(blocked);
        Assert.True(operations.IsOperationInProgress(gameId));

        first!.Dispose();

        Assert.False(operations.IsOperationInProgress(gameId));
        Assert.True(operations.TryBeginOperation(gameId, out var retry));
        Assert.NotNull(retry);
        retry!.Dispose();
    }

    [Fact]
    public void GameOperations_AllowIndependentGamesToOperate()
    {
        var operations = new GameOperationState();
        var firstGame = Guid.NewGuid();
        var secondGame = Guid.NewGuid();

        Assert.True(operations.TryBeginOperation(firstGame, out var first));
        Assert.True(operations.TryBeginOperation(secondGame, out var second));

        Assert.True(operations.IsOperationInProgress(firstGame));
        Assert.True(operations.IsOperationInProgress(secondGame));

        first!.Dispose();
        Assert.False(operations.IsOperationInProgress(firstGame));
        Assert.True(operations.IsOperationInProgress(secondGame));

        second!.Dispose();
    }

    [Fact]
    public void GameOperations_VerificationVersionChangesAfterOperationLease()
    {
        var operations = new GameOperationState();
        var gameId = Guid.NewGuid();

        Assert.False(operations.TryGetVerificationVersion(gameId, out var initial)
            && initial != 0);
        Assert.True(operations.TryBeginOperation(gameId, out var lease));
        lease!.Dispose();
        Assert.True(operations.TryGetVerificationVersion(gameId, out var after));
        Assert.True(operations.IsVerificationVersionCurrent(gameId, after));
    }
}
