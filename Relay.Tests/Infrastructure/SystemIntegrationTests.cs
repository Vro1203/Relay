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

    [Fact]
    public async Task GameOperations_UserPreemptsVerificationWithoutAllowingConcurrentWriters()
    {
        var operations = new GameOperationState();
        var gameId = Guid.NewGuid();
        Assert.True(operations.TryBeginVerification(gameId, default, out var verification));
        using var background = verification!;
        Assert.False(operations.TryBeginVerification(gameId, default, out _));
        var waiting = Task.Delay(Timeout.InfiniteTimeSpan, background.CancellationToken);

        Assert.True(operations.TryBeginOperation(gameId, out var operation));
        using (operation)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
            Assert.False(operations.IsVerificationVersionCurrent(gameId, background.Version));
            Assert.False(operations.TryBeginOperation(gameId, out _));
            Assert.False(operations.TryBeginVerification(gameId, default, out _));
        }
        background.Dispose();
        using var cancellation = new CancellationTokenSource();
        Assert.True(operations.TryBeginVerification(gameId, cancellation.Token, out var retry));
        using (retry)
        {
            cancellation.Cancel();
            Assert.True(retry!.CancellationToken.IsCancellationRequested);
        }
        Assert.True(operations.TryBeginVerification(gameId, default, out var afterCancellation));
        afterCancellation!.Dispose();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GameOperations_CancellationCallbackFailureDoesNotLeakWriterLease(bool tryBegin)
    {
        var operations = new GameOperationState();
        var gameId = Guid.NewGuid();
        Assert.True(operations.TryBeginVerification(gameId, default, out var verification));
        using var background = verification!;
        using var registration = background.CancellationToken.Register(() => throw new IOException("Cancellation fixture"));
        Assert.Throws<AggregateException>(() =>
        {
            if (tryBegin)
                operations.TryBeginOperation(gameId, out _);
            else
                operations.BeginOperation(gameId);
        });
        Assert.False(operations.IsOperationInProgress(gameId));
        Assert.True(operations.TryBeginOperation(gameId, out var retry));
        using (retry)
        {
            using (operations.BeginOperation(gameId))
                Assert.True(operations.IsOperationInProgress(gameId));
            Assert.True(operations.IsOperationInProgress(gameId));
        }
        Assert.False(operations.IsOperationInProgress(gameId));
    }
}
