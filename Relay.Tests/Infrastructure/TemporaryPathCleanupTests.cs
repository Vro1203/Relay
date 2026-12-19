using Relay.Core.Interfaces;
using Relay.Infrastructure.Storage;
using Xunit;

namespace Relay.Tests.Infrastructure;

public sealed class TemporaryPathCleanupTests
{
    [Fact]
    public async Task DeleteAsync_LogsWhenCleanupCannotRemovePath()
    {
        var root = Path.Combine(Path.GetTempPath(), $"Relay-{Guid.NewGuid():N}");
        var undeletablePath = Path.Combine(root, "undeletable.tmp");
        Directory.CreateDirectory(undeletablePath);
        var logger = new RecordingOperationLogger();

        try
        {
            await TemporaryPathCleanup.DeleteFileAsync(undeletablePath, "test", logger);

            Assert.Contains(logger.Messages, message =>
                message.StartsWith("WARN:", StringComparison.Ordinal)
                && message.Contains("undeletable.tmp", StringComparison.Ordinal));
            Assert.True(Directory.Exists(undeletablePath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DeleteDirectoryAsync_LogsWhenCleanupCannotRemovePath()
    {
        var root = Path.Combine(Path.GetTempPath(), $"Relay-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var undeletablePath = Path.Combine(root, "undeletable.tmp");
        await File.WriteAllTextAsync(undeletablePath, "fixture");
        var logger = new RecordingOperationLogger();

        try
        {
            await TemporaryPathCleanup.DeleteDirectoryAsync(undeletablePath, "test", logger);

            Assert.Contains(logger.Messages, message =>
                message.StartsWith("WARN:", StringComparison.Ordinal)
                && message.Contains("undeletable.tmp", StringComparison.Ordinal));
            Assert.True(File.Exists(undeletablePath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class RecordingOperationLogger : IOperationLogger
    {
        public List<string> Messages { get; } = [];

        public Task WriteAsync(
            string level,
            string message,
            CancellationToken cancellationToken = default)
        {
            Messages.Add($"{level}:{message}");
            return Task.CompletedTask;
        }
    }
}
