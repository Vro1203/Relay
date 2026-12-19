using System.Security.Cryptography;
using System.Text;
using Relay.Infrastructure.Storage;
using Xunit;

namespace Relay.Tests.Infrastructure;

public sealed class GameEngineDetectorCacheTests
{
    [Fact]
    public async Task DetectAsync_DoesNotReuseFingerprintWhenRelevantFilesExceedCacheSample()
    {
        var root = Path.Combine(Path.GetTempPath(), $"Relay-Engine-Cache-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var normalizedRoot = Path.GetFullPath(root).TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar);
        var cacheKey = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(normalizedRoot + "|GE-EXE-Scan-10.0")));
        var cachePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Relay",
            "EngineDetectionCache",
            cacheKey + ".json");

        try
        {
            for (var index = 0; index < 500; index++)
            {
                await File.WriteAllTextAsync(
                    Path.Combine(root, $"unrelated-{index:D3}.tmp"),
                    "fixture");
            }

            var detector = new GameEngineDetector();
            var initial = await detector.DetectAsync(root);
            Assert.Equal("NK", initial.Status);

            var binaries = Path.Combine(root, "Binaries", "Win64");
            var paks = Path.Combine(root, "Content", "Paks");
            Directory.CreateDirectory(binaries);
            Directory.CreateDirectory(paks);
            await File.WriteAllBytesAsync(
                Path.Combine(binaries, "Fixture-Win64-Shipping.exe"),
                [0x4D, 0x5A]);
            var pak = new byte[64];
            pak[60] = 0xE1;
            pak[61] = 0x12;
            pak[62] = 0x6F;
            pak[63] = 0x5A;
            await File.WriteAllBytesAsync(Path.Combine(paks, "Fixture.pak"), pak);

            var refreshed = await detector.DetectAsync(root);

            Assert.Equal("UE", refreshed.Status);
            Assert.True(refreshed.UnrealScore >= 60);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            if (File.Exists(cachePath))
                File.Delete(cachePath);
        }
    }
}
