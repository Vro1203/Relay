using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Reflection.PortableExecutable;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

public sealed class GameEngineDetector : IGameEngineDetector
{
    private const string DetectionRulesVersion = "GE-EXE-Scan-10.0";
    private const int UnrealThreshold = 60;
    private const int UnrealExeMinimumScore = 70;
    private const int GodotMinimumScore = 70;
    private const int EngineLeadMinimum = 30;
    private const int MaximumFingerprintEntries = 500;
    private static readonly ConcurrentDictionary<string, EngineCacheEntry> MemoryCache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly AppDataPaths _paths;

    public GameEngineDetector(AppDataPaths? paths = null)
    {
        _paths = paths ?? new AppDataPaths();
    }

    private bool IsTestDataRoot =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RELAY_TEST_DATA_ROOT"));

    private string RelayAuxiliaryDirectory(string childDirectory)
    {
        if (IsTestDataRoot)
            return Path.Combine(_paths.RootDirectory, childDirectory);

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Relay",
            childDirectory);
    }

    public async Task<EngineDetectionResult> DetectAsync(
        string installPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installPath);
        var fullPath = Path.GetFullPath(installPath);
        if (!Directory.Exists(fullPath))
        {
            return new EngineDetectionResult
            {
                EngineName = "Unknown Engine",
                Score = 0,
                Status = "NK",
                UnrealScore = 0,
                GodotScore = 0,
                DeepScanRequired = false
            };
        }

        var cacheProbe = await Task.Run(() =>
        {
            var key = CreateCacheKey(fullPath);
            var isCached = TryReadCache(fullPath, key, out var cachedResult);
            return (Key: key, IsCached: isCached, Result: cachedResult);
        }, cancellationToken).ConfigureAwait(false);
        if (cacheProbe.IsCached)
            return cacheProbe.Result;

        var paths = await Task.Run(() =>
        {
            var found = new List<string>();
            foreach (var path in EnumerateFiles(fullPath, cancellationToken))
            {
                if (!IsIgnoredEnginePath(fullPath, path))
                    found.Add(path);
            }
            return found;
        }, cancellationToken).ConfigureAwait(false);

        var (unrealScore, unrealName, unrealEvidence, detectedExecutablePath) =
            await DetectUnrealAsync(fullPath, paths, cancellationToken).ConfigureAwait(false);
        var godot = await DetectGodotAsync(fullPath, paths, unrealScore, cancellationToken)
            .ConfigureAwait(false);
        var unity = await DetectUnityAsync(fullPath, paths, cancellationToken).ConfigureAwait(false);

        EngineDetectionResult result;
        var godotCanWin = godot.Score >= GodotMinimumScore &&
                          godot.Score - unrealScore >= EngineLeadMinimum &&
                          godot.HasStrongEvidence;
        var unrealCanWin = unrealScore >= UnrealThreshold &&
                           unrealScore - godot.Score >= EngineLeadMinimum;
        var unityCanWin = unity.Score >= 70 &&
                          unity.Score - unrealScore >= EngineLeadMinimum &&
                          unity.Score - godot.Score >= EngineLeadMinimum;
        var deepScanRequired = (godot.Score is >= 40 and < 70) ||
                               (unrealScore is >= 40 and < UnrealThreshold) ||
                               (unity.Score is >= 40 and < 70) ||
                               (godot.Score >= 70 && unrealScore >= 40 &&
                                Math.Abs(godot.Score - unrealScore) < EngineLeadMinimum) ||
                               (unity.Score >= 70 && Math.Abs(unity.Score - Math.Max(unrealScore, godot.Score)) < EngineLeadMinimum);

        if (unityCanWin)
        {
            result = new EngineDetectionResult
            {
                EngineName = unity.EngineName,
                Score = unity.Score,
                Status = "UN",
                UnrealScore = unrealScore,
                GodotScore = godot.Score,
                UnityScore = unity.Score,
                UnityRuntime = unity.Runtime,
                Architecture = unity.Architecture,
                EngineVersion = unity.EngineVersion,
                DeepScanRequired = false,
                DetectedExecutablePath = unity.DetectedExecutablePath
            };
        }
        else if (godotCanWin)
        {
            result = new EngineDetectionResult
            {
                EngineName = godot.EngineName,
                Score = godot.Score,
                Status = "GE",
                UnrealScore = unrealScore,
                GodotScore = godot.Score,
                UnityScore = unity.Score,
                DeepScanRequired = false
            };
        }
        else if (unrealCanWin)
        {
            result = new EngineDetectionResult
            {
                EngineName = unrealName,
                Score = unrealScore,
                Status = "UE",
                UnrealScore = unrealScore,
                GodotScore = godot.Score,
                UnityScore = unity.Score,
                DeepScanRequired = false,
                DetectedExecutablePath = detectedExecutablePath
            };
        }
        else
        {
            result = new EngineDetectionResult
            {
                EngineName = "Unknown Engine",
                Score = Math.Max(unrealScore, Math.Max(godot.Score, unity.Score)),
                Status = "NK",
                UnrealScore = unrealScore,
                GodotScore = godot.Score,
                UnityScore = unity.Score,
                UnityRuntime = unity.Runtime,
                Architecture = unity.Architecture,
                EngineVersion = unity.EngineVersion,
                DeepScanRequired = deepScanRequired,
                DetectedExecutablePath = detectedExecutablePath
            };
        }

        var evidence = unrealEvidence.Concat(godot.Evidence).Concat(unity.Evidence).ToList();
        WriteDiagnostic(fullPath, result, paths, evidence);
        WriteCache(fullPath, cacheProbe.Key, result);
        return result;
    }

    private static IEnumerable<string> EnumerateDirectoriesSafe(
        string root,
        bool failOnAccessErrors = false)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            string[]? directories = null;
            try
            {
                directories = Directory.GetDirectories(directory);
            }
            catch (UnauthorizedAccessException) when (!failOnAccessErrors) { }
            catch (IOException) when (!failOnAccessErrors) { }
            if (directories is null)
                continue;
            foreach (var child in directories)
            {
                if (IsIgnoredEnginePath(root, child))
                    continue;
                yield return child;
                pending.Push(child);
            }
        }
    }

    private static IEnumerable<string> EnumerateFiles(
        string root,
        CancellationToken cancellationToken,
        bool failOnAccessErrors = false)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            if (IsIgnoredEnginePath(root, directory))
                continue;
            string[]? files = null;
            string[]? directories = null;
            try
            {
                files = Directory.GetFiles(directory);
            }
            catch (UnauthorizedAccessException) when (!failOnAccessErrors) { }
            catch (IOException) when (!failOnAccessErrors) { }
            if (files is not null)
            {
                foreach (var file in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return file;
                }
            }
            try
            {
                directories = Directory.GetDirectories(directory);
            }
            catch (UnauthorizedAccessException) when (!failOnAccessErrors) { }
            catch (IOException) when (!failOnAccessErrors) { }
            if (directories is null)
                continue;
            foreach (var child in directories)
                pending.Push(child);
        }
    }

    private sealed record UnityDetectionResult(
        int Score,
        bool HasStrongEvidence,
        string EngineName,
        string? Runtime,
        string? Architecture,
        string? EngineVersion,
        string? DetectedExecutablePath,
        List<string> Evidence);

    private static async Task<UnityDetectionResult> DetectUnityAsync(
        string root,
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken)
    {
        var rules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var evidence = new List<string>();
        var strongEvidence = false;
        string? runtime = null;
        string? architecture = null;
        string? engineVersion = null;
        string? detectedExecutablePath = null;

        var exes = paths
            .Where(path => path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            .Where(path => IsValidPeExecutable(path))
            .Where(path => !IsExcludedUnityExecutable(path))
            .Where(path => !IsIgnoredEnginePath(root, path))
            .OrderByDescending(path => new FileInfo(path).Length)
            .ToList();

        UnityExeScanResult? bestExe = null;
        foreach (var exe in exes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await ScanUnityExecutableAsync(exe, cancellationToken);
            if (result is not null
                && (bestExe is null
                    || result.Score > bestExe.Score
                    || (result.Score == bestExe.Score
                        && IsBetterUnityExecutableCandidate(exe, detectedExecutablePath, root))))
            {
                bestExe = result;
                detectedExecutablePath = exe;
            }
        }

        var exeScore = bestExe?.Score ?? 0;
        if (bestExe is not null)
        {
            rules.UnionWith(bestExe.Rules);
            evidence.AddRange(bestExe.Evidence.Select(item => $"EXE {item}"));
            architecture = bestExe.Architecture;
            engineVersion = bestExe.EngineVersion;
            strongEvidence = bestExe.HasStrongEvidence;
        }

        var fallback = await ScanUnityFallbackAsync(root, paths, cancellationToken);
        foreach (var rule in fallback.Rules)
            rules.Add(rule);
        evidence.AddRange(fallback.Evidence.Select(item => $"Fallback {item}"));
        strongEvidence |= fallback.HasStrongEvidence;
        runtime ??= fallback.Runtime;
        architecture ??= fallback.Architecture;
        engineVersion ??= fallback.EngineVersion;

        if (rules.Contains("UnityPlayer.dll"))
            rules.Remove("UnityPlayer.dll (text)");

        var score = CalculateUnityScore(rules);
        if (exeScore > score)
        {
            score = exeScore;
        }
        if (fallback.Score > score)
        {
            score = fallback.Score;
        }

        foreach (var rule in rules)
        {
            var points = UnityRulePoints(rule);
            if (points > 0 && !evidence.Any(item => item.Contains(rule, StringComparison.OrdinalIgnoreCase)))
                evidence.Add($"{rule}: +{points}");
        }

        var engineName = "Unity";
        if (!string.IsNullOrWhiteSpace(engineVersion))
            engineName = $"Unity {engineVersion}";

        return new UnityDetectionResult(
            score,
            strongEvidence,
            engineName,
            runtime,
            architecture,
            engineVersion,
            detectedExecutablePath,
            evidence);
    }

    private sealed record UnityExeScanResult(
        int Score,
        bool HasStrongEvidence,
        string? Architecture,
        string? EngineVersion,
        IReadOnlySet<string> Rules,
        List<string> Evidence);

    private static async Task<UnityExeScanResult?> ScanUnityExecutableAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var rules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var evidence = new List<string>();
        string? engineVersion = null;
        string? architecture = GetPeArchitecture(path);

        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var chunk = new byte[64 * 1024];
            var overlap = new byte[1024];
            var overlapCount = 0;
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var combined = new byte[overlapCount + read];
                Array.Copy(overlap, 0, combined, 0, overlapCount);
                Array.Copy(chunk, 0, combined, overlapCount, read);

                foreach (var content in new[] { Encoding.ASCII.GetString(combined), Encoding.Unicode.GetString(combined) })
                {
                    AddUnityTextRule(rules, content);
                    engineVersion ??= ExtractUnityVersion(content);
                }
                if (ContainsBytes(combined, "UnityMain"u8))
                    rules.Add("UnityMain");
                if (ContainsBytes(combined, "UnityPlayer.dll"u8))
                    rules.Add("UnityPlayer.dll");

                overlapCount = Math.Min(overlap.Length, combined.Length);
                Array.Copy(combined, combined.Length - overlapCount, overlap, 0, overlapCount);
            }
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }

        if (rules.Contains("UnityPlayer.dll"))
            rules.Remove("UnityPlayer.dll (text)");

        var score = CalculateUnityScore(rules);
        foreach (var rule in rules)
        {
            var points = UnityRulePoints(rule);
            if (points > 0)
                evidence.Add($"{rule}: +{points}");
        }
        if (score <= 0)
            return null;

        var hasStrongEvidence =
            rules.Contains("UnityMain") ||
            rules.Contains("UnityPlayer.dll");
        return new UnityExeScanResult(score, hasStrongEvidence, architecture, engineVersion, rules, evidence);
    }

    private sealed record UnityFallbackResult(
        int Score,
        bool HasStrongEvidence,
        string? Runtime,
        string? Architecture,
        string? EngineVersion,
        IReadOnlySet<string> Rules,
        List<string> Evidence);

    private static async Task<UnityFallbackResult> ScanUnityFallbackAsync(
        string root,
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken)
    {
        var rules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var evidence = new List<string>();
        string? runtime = null;
        string? engineVersion = null;
        string? architecture = null;

        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (name.Equals("UnityPlayer.dll", StringComparison.OrdinalIgnoreCase) &&
                IsValidPeExecutable(path))
            {
                rules.Add("UnityPlayer.dll");
                evidence.Add("UnityPlayer.dll (verified): +100");
                architecture ??= GetPeArchitecture(path);
                engineVersion ??= await ReadUnityVersionAsync(path, cancellationToken);
            }
            else if (name.Equals("UnityEngine.CoreModule.dll", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("UnityEngine.dll", StringComparison.OrdinalIgnoreCase))
            {
                rules.Add("UnityEngine.dll");
            }
            else if (name.Equals("globalgamemanagers", StringComparison.OrdinalIgnoreCase) &&
                     IsValidUnityGlobalGameManagers(path))
            {
                rules.Add("globalgamemanagers");
                evidence.Add("globalgamemanagers (valid): +50");
                engineVersion ??= await ReadUnityVersionAsync(path, cancellationToken);
            }
            else if (name.Equals("GameAssembly.dll", StringComparison.OrdinalIgnoreCase))
            {
                rules.Add("GameAssembly.dll");
            }
            else if (name.Equals("global-metadata.dat", StringComparison.OrdinalIgnoreCase) &&
                     IsValidUnityGlobalMetadata(path))
            {
                rules.Add("global-metadata.dat");
                evidence.Add("global-metadata.dat (valid): +35");
            }
            else if (name.Equals("Assembly-CSharp.dll", StringComparison.OrdinalIgnoreCase))
            {
                rules.Add("Assembly-CSharp.dll");
            }
            else if (name.Equals("resources.assets", StringComparison.OrdinalIgnoreCase) ||
                     (name.StartsWith("sharedassets", StringComparison.OrdinalIgnoreCase) &&
                      name.EndsWith(".assets", StringComparison.OrdinalIgnoreCase)))
            {
                rules.Add("Unity assets");
            }
            else if (name.Equals("UnityCrashHandler64.exe", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("UnityCrashHandler32.exe", StringComparison.OrdinalIgnoreCase))
            {
                rules.Add("UnityCrashHandler");
            }
            else if (name.Equals("boot.config", StringComparison.OrdinalIgnoreCase))
            {
                if (IsValidUnityBootConfig(path))
                    rules.Add("boot.config");
            }
            else if (name.Equals("level0", StringComparison.OrdinalIgnoreCase))
            {
                if (IsValidUnityLevel0(path))
                    rules.Add("level0");
            }
        }

        foreach (var directory in EnumerateDirectoriesSafe(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(root, directory);
            var segments = relative.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            foreach (var segment in segments)
            {
                if (segment.Equals("MonoBleedingEdge", StringComparison.OrdinalIgnoreCase) ||
                    segment.Equals("Mono", StringComparison.OrdinalIgnoreCase))
                {
                    rules.Add(segment.Equals("MonoBleedingEdge", StringComparison.OrdinalIgnoreCase)
                        ? "MonoBleedingEdge"
                        : "Mono");
                }
                else if (segment.Equals("il2cpp_data", StringComparison.OrdinalIgnoreCase))
                {
                    rules.Add("il2cpp_data");
                }
                else if (segment.Equals("Managed", StringComparison.OrdinalIgnoreCase))
                {
                    rules.Add("Managed");
                }
                else if (segment.Equals("StreamingAssets", StringComparison.OrdinalIgnoreCase))
                {
                    rules.Add("StreamingAssets");
                }
                else if (segment.EndsWith("_Data", StringComparison.OrdinalIgnoreCase))
                {
                    rules.Add("Unity _Data");
                }
            }
        }

        var hasIl2Cpp =
            rules.Contains("GameAssembly.dll") ||
            rules.Contains("il2cpp_data") ||
            rules.Contains("global-metadata.dat");
        var hasMono =
            rules.Contains("MonoBleedingEdge") ||
            rules.Contains("Mono") ||
            rules.Contains("Managed");
        if (hasIl2Cpp && !hasMono)
            runtime = "IL2CPP";
        else if (hasMono && !hasIl2Cpp)
            runtime = "Mono";
        else if (hasIl2Cpp)
            runtime = "IL2CPP";

        foreach (var rule in rules)
        {
            var points = UnityFallbackRulePoints(rule);
            if (points > 0)
                evidence.Add($"{rule}: +{points}");
        }

        var strongEvidence =
            rules.Contains("UnityPlayer.dll") ||
            (rules.Contains("GameAssembly.dll") && rules.Contains("global-metadata.dat")) ||
            (rules.Contains("UnityEngine.dll") && rules.Contains("globalgamemanagers"));

        var score = 0;
        foreach (var rule in rules)
            score += UnityFallbackRulePoints(rule);

        return new UnityFallbackResult(
            score,
            strongEvidence,
            runtime,
            architecture,
            engineVersion,
            rules,
            evidence);
    }

    private static void AddUnityTextRule(ISet<string> rules, string content)
    {
        var signatures = new[]
        {
            "UnityMain", "UnityPlayer.dll (text)", "Unity Technologies", "UnityEngine",
            "UnityPlayer", "UnityCrashHandler", "il2cpp_init", "mono_jit_init"
        };
        foreach (var signature in signatures)
        {
            if (signature == "UnityPlayer.dll (text)")
            {
                if (content.Contains("UnityPlayer.dll", StringComparison.OrdinalIgnoreCase))
                    rules.Add(signature);
            }
            else if (content.Contains(signature, StringComparison.OrdinalIgnoreCase))
                rules.Add(signature);
        }
    }

    private static int CalculateUnityScore(IReadOnlySet<string> rules)
    {
        var score = 0;
        foreach (var rule in rules)
            score += UnityRulePoints(rule);
        return score;
    }

    private static int UnityRulePoints(string rule) => rule switch
    {
        "UnityMain" => 100,
        "UnityPlayer.dll" => 90,
        "UnityPlayer.dll (text)" => 40,
        "Unity Technologies" => 30,
        "UnityEngine" => 25,
        "UnityPlayer" => 20,
        "UnityCrashHandler" => 15,
        "il2cpp_init" => 15,
        "mono_jit_init" => 5,
        _ => 0
    };

    private static int UnityFallbackRulePoints(string rule) => rule switch
    {
        "UnityPlayer.dll" => 100,
        "UnityEngine.dll" => 50,
        "globalgamemanagers" => 50,
        "GameAssembly.dll" => 40,
        "global-metadata.dat" => 35,
        "Assembly-CSharp.dll" => 30,
        "Unity assets" => 20,
        "UnityCrashHandler" => 15,
        "boot.config" => 10,
        "level0" => 10,
        "Unity _Data" => 30,
        "MonoBleedingEdge" => 25,
        "il2cpp_data" => 25,
        "Managed" => 10,
        "Mono" => 10,
        "StreamingAssets" => 5,
        _ => 0
    };

    private static bool IsExcludedUnityExecutable(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        return name.Contains("Launcher", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Installer", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Setup", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Uninstall", StringComparison.OrdinalIgnoreCase)
            || name.Contains("UnityCrashHandler", StringComparison.OrdinalIgnoreCase)
            || name.Contains("UnityHub", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsBetterUnityExecutableCandidate(
        string candidate,
        string? current,
        string root)
    {
        if (string.IsNullOrWhiteSpace(current))
            return true;
        return new FileInfo(candidate).Length > new FileInfo(current).Length;
    }

    private static string? GetPeArchitecture(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[64];
            if (stream.Read(header) < 64)
                return null;
            var peOffset = BinaryPrimitives.ReadInt32LittleEndian(header[60..64]);
            stream.Position = peOffset;
            Span<byte> pe = stackalloc byte[6];
            if (stream.Read(pe) < 6)
                return null;
            var machine = BinaryPrimitives.ReadUInt16LittleEndian(pe[4..]);
            return machine switch
            {
                0x14c => "x86",
                0x8664 => "x64",
                _ => null
            };
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> ReadUnityVersionAsync(
        string path,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var buffer = new byte[64 * 1024];
            var overlap = new byte[1024];
            var overlapCount = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                var combined = new byte[overlapCount + read];
                Array.Copy(overlap, 0, combined, 0, overlapCount);
                Array.Copy(buffer, 0, combined, overlapCount, read);
                foreach (var content in new[] { Encoding.ASCII.GetString(combined), Encoding.Unicode.GetString(combined) })
                {
                    var version = ExtractUnityVersion(content);
                    if (!string.IsNullOrWhiteSpace(version))
                        return version;
                }
                overlapCount = Math.Min(overlap.Length, combined.Length);
                Array.Copy(combined, combined.Length - overlapCount, overlap, 0, overlapCount);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    private static string? ExtractUnityVersion(string content)
    {
        var match = Regex.Match(
            content,
            @"(?<![0-9])((?:20\d{2}|6000)\.\d+\.\d+(?:[A-Za-z]+\d*)?|\b(?:20\d{2}|6000)\.\d+\b)(?![0-9])",
            RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static bool IsValidUnityGlobalGameManagers(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length is < 16 or > 1_000_000_000)
                return false;
            Span<byte> header = stackalloc byte[16];
            using var stream = File.OpenRead(path);
            if (stream.Read(header) < header.Length)
                return false;
            return !header[..12].ToArray().All(static value => value == 0);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsValidUnityGlobalMetadata(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length < 64)
                return false;
            Span<byte> header = stackalloc byte[8];
            using var stream = File.OpenRead(path);
            if (stream.Read(header) < header.Length)
                return false;
            var sanity = BinaryPrimitives.ReadInt32LittleEndian(header[..4]);
            return sanity is >= 0 and <= 2_147_483_647 &&
                   BinaryPrimitives.ReadInt32LittleEndian(header[4..]) is >= 0 and <= 2_147_483_647;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsValidUnityBootConfig(string path)
    {
        try
        {
            var text = File.ReadAllText(path);
            return text.Contains("player-", StringComparison.OrdinalIgnoreCase)
                || text.Contains("wait-for-native-debugger", StringComparison.OrdinalIgnoreCase)
                || text.Contains("gfx-", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsValidUnityLevel0(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length < 16)
                return false;
            Span<byte> header = stackalloc byte[16];
            using var stream = File.OpenRead(path);
            return stream.Read(header) >= header.Length;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<(int Score, string EngineName, List<string> Evidence, string? DetectedExecutablePath)> DetectUnrealAsync(
        string root,
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken)
    {
        var exeScan = await FindAndScanUnrealExecutableAsync(root, cancellationToken);
        if (exeScan is not null && exeScan.Score >= UnrealExeMinimumScore)
        {
            exeScan.Evidence.Insert(0, $"EXE Scan 1.0: {exeScan.Path}");
            return (exeScan.Score, exeScan.EngineName, exeScan.Evidence, exeScan.Path);
        }

        var score = 0;
        var evidence = new List<string>();
        var engineName = "Nieznany";

        var releaseMarker = await ScanUnrealExecutablesAsync(paths, cancellationToken);
        if (releaseMarker is not null)
        {
            score += 60;
            evidence.Add($"UE release marker in executable: +60 ({releaseMarker.Major}.{releaseMarker.Minor})");
            engineName = releaseMarker.Major == 5
                ? "Unreal Engine 5"
                : releaseMarker.Major == 4
                    ? "Unreal Engine 4"
                    : "Unreal Engine";
        }
        if (paths.Any(IsValidPak))
        {
            score += 40;
            evidence.Add("Valid Unreal PAK signature: +40");
        }
        var ioStorePair = paths.Where(path => path.EndsWith(".utoc", StringComparison.OrdinalIgnoreCase))
            .Any(utoc => paths.Any(ucas =>
                ucas.EndsWith(".ucas", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetDirectoryName(utoc), Path.GetDirectoryName(ucas), StringComparison.OrdinalIgnoreCase) &&
                IsValidIoStorePair(utoc, ucas)));
        if (ioStorePair)
        {
            score += 40;
            evidence.Add("Valid .utoc + .ucas IoStore pair: +40");
        }
        var directories = paths.Select(Path.GetDirectoryName)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Cast<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
                directories.Add(directory);
        }
        catch { }

        if (directories.Any(path => HasDirectorySequence(path, root, "Binaries", "Win64")))
        {
            score += 20;
            evidence.Add("Binaries/Win64 directory: +20");
        }
        if (directories.Any(path => HasDirectorySequence(path, root, "Content", "Paks")))
        {
            score += 20;
            evidence.Add("Content/Paks directory: +20");
        }
        if (paths.Any(path => HasShippingExecutableName(path) &&
                              HasDirectorySequence(path, root, "Binaries", "Win64")))
        {
            score += 15;
            evidence.Add("Win64 shipping executable: +15");
        }
        if (paths.Any(path => path.EndsWith(".uplugin", StringComparison.OrdinalIgnoreCase) &&
                              IsValidPlugin(path)))
        {
            score += 15;
            evidence.Add("Valid Unreal .uplugin: +15");
        }
        if (paths.Any(path => Path.GetFileName(path).Equals("UnrealCEFSubProcess.exe", StringComparison.OrdinalIgnoreCase)))
        {
            score += 10;
            evidence.Add("UnrealCEFSubProcess.exe: +10");
        }
        if (paths.Any(path => Path.GetFileName(path).Equals("CrashReportClient.exe", StringComparison.OrdinalIgnoreCase)))
        {
            score += 5;
            evidence.Add("CrashReportClient.exe: +5");
        }
        if (engineName == "Nieznany" &&
            (evidence.Any(item => item.Contains("UE release marker", StringComparison.Ordinal)) ||
             evidence.Any(item => item.Contains("Valid Unreal PAK", StringComparison.Ordinal)) ||
             evidence.Any(item => item.Contains("IoStore", StringComparison.Ordinal))))
        {
            engineName = "Unreal Engine";
        }
        return (score, engineName, evidence, exeScan?.Path);
    }

    private sealed record UnrealExeScanResult(
        string Path,
        int Score,
        string EngineName,
        int Major,
        int Minor,
        List<string> Evidence);

    private static async Task<UnrealExeScanResult?> FindAndScanUnrealExecutableAsync(
        string root,
        CancellationToken cancellationToken)
    {
        var candidates = await Task.Run(() => FindUnrealExecutableCandidates(root), cancellationToken);
        UnrealExeScanResult? best = null;
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsValidPeExecutable(candidate))
                continue;
            var result = await ScanUnrealExecutableAsync(candidate, cancellationToken);
            if (result is not null &&
                (best is null || result.Score > best.Score ||
                 (result.Score == best.Score && IsBetterExecutableCandidate(candidate, best.Path, root))))
            {
                best = result;
            }
        }
        return best;
    }

    private static IReadOnlyList<string> FindUnrealExecutableCandidates(string root)
    {
        var exes = EnumerateFiles(root, CancellationToken.None)
            .Where(path => path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            .Where(path => !IsIgnoredEnginePath(root, path))
            .Where(path => !IsExcludedUnrealExecutable(path))
            .Where(IsValidPeExecutable)
            .ToList();

        return exes.OrderBy(path =>
        {
            var relative = Path.GetRelativePath(root, path).Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            var segments = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            var name = Path.GetFileName(path);
            var parent = Path.GetDirectoryName(relative)?.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar) ?? string.Empty;
            if (parent.EndsWith("Binaries\\Win64", StringComparison.OrdinalIgnoreCase)
                && HasShippingExecutableName(path))
                return 0;
            if (parent.EndsWith("Binaries\\Win64", StringComparison.OrdinalIgnoreCase))
                return 1;
            if (parent.EndsWith("Binaries\\Win32", StringComparison.OrdinalIgnoreCase))
                return 2;
            if (segments.Length == 1)
                return 3;
            return 4;
        }).ThenByDescending(path => new FileInfo(path).Length).ToList();
    }

    private static bool IsBetterExecutableCandidate(string candidate, string other, string root)
    {
        var candidates = FindUnrealExecutableCandidates(root);
        var candidateIndex = candidates.ToList().FindIndex(path =>
            string.Equals(path, candidate, StringComparison.OrdinalIgnoreCase));
        var otherIndex = candidates.ToList().FindIndex(path =>
            string.Equals(path, other, StringComparison.OrdinalIgnoreCase));
        return candidateIndex >= 0 && (otherIndex < 0 || candidateIndex < otherIndex);
    }

    private static bool IsExcludedUnrealExecutable(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        if (name.EndsWith("-CrashReport", StringComparison.OrdinalIgnoreCase)
            || name.Contains("CrashReport", StringComparison.OrdinalIgnoreCase)
            || name.Contains("AntiCheat", StringComparison.OrdinalIgnoreCase)
            || name.Contains("EasyAntiCheat", StringComparison.OrdinalIgnoreCase)
            || name.Contains("BattlEye", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Installer", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Uninstall", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Launcher", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Setup", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Bootstrapper", StringComparison.OrdinalIgnoreCase)
            || name.Equals("UE4PrereqSetup", StringComparison.OrdinalIgnoreCase)
            || name.Equals("UnrealCEFSubProcess", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static bool IsValidPeExecutable(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> dosHeader = stackalloc byte[64];
            if (stream.Read(dosHeader) < dosHeader.Length ||
                dosHeader[0] != (byte)'M' || dosHeader[1] != (byte)'Z')
                return false;
            var peOffset = BinaryPrimitives.ReadInt32LittleEndian(dosHeader[60..64]);
            if (peOffset < 64 || peOffset > stream.Length - 24)
                return false;
            stream.Position = peOffset;
            Span<byte> peSignature = stackalloc byte[24];
            if (stream.Read(peSignature) < peSignature.Length ||
                peSignature[0] != (byte)'P' || peSignature[1] != (byte)'E' ||
                peSignature[2] != 0 || peSignature[3] != 0)
                return false;
            var machine = BinaryPrimitives.ReadUInt16LittleEndian(peSignature[4..]);
            if (machine is not 0x14c and not 0x8664)
                return false;
            var sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(peSignature[6..]);
            return sectionCount is > 0 and <= 96;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static async Task<UnrealExeScanResult?> ScanUnrealExecutableAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var signatures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var major = 0;
        var minor = 0;
        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var chunk = new byte[64 * 1024];
            var overlap = new byte[1024];
            var overlapCount = 0;
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var combined = new byte[overlapCount + read];
                Array.Copy(overlap, 0, combined, 0, overlapCount);
                Array.Copy(chunk, 0, combined, overlapCount, read);

                var ascii = Encoding.ASCII.GetString(combined);
                var utf16 = Encoding.Unicode.GetString(combined);
                foreach (var content in new[] { ascii, utf16 })
                {
                    foreach (var signature in FindMatchedSignatureNames(content, ref major, ref minor))
                        signatures.Add(signature);
                }

                overlapCount = Math.Min(overlap.Length, combined.Length);
                Array.Copy(combined, combined.Length - overlapCount, overlap, 0, overlapCount);
            }
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }

        var evidence = new List<string>();
        var score = 0;
        var engineName = "Unreal Engine";
        foreach (var signature in signatures.OrderBy(signature => signature, StringComparer.OrdinalIgnoreCase))
        {
            var points = signature switch
            {
                "UE5+Release" => 100,
                "UE4+Release" => 100,
                "UE5+Main" => 90,
                "Unreal Engine" => 40,
                "UnrealEngine" => 30,
                "/Script/Engine" => 30,
                "/Script/CoreUObject" => 30,
                "FEngineLoop" => 25,
                "FPackageName" => 20,
                "CoreUObject" => 20,
                "LogPakFile" => 20,
                "LogIoStore" => 20,
                "UObject" => 10,
                "FName" => 5,
                _ => 0
            };
            if (points > 0)
            {
                score += points;
                evidence.Add($"{signature}: +{points}");
            }
        }

        if (major == 5)
            engineName = minor > 0 ? $"Unreal Engine 5.{minor}" : "Unreal Engine 5";
        else if (major == 4)
            engineName = minor > 0 ? $"Unreal Engine 4.{minor}" : "Unreal Engine 4";

        if (score <= 0)
            return null;
        return new UnrealExeScanResult(path, score, engineName, major, minor, evidence);
    }

    private static IReadOnlyCollection<string> FindMatchedSignatureNames(
        string content,
        ref int major,
        ref int minor)
    {
        var names = new List<string>();
        var release = Regex.Match(
            content,
            @"\+\+\+UE(?<major>4|5)\+Release-(?<version>\d+(?:\.\d+)*)",
            RegexOptions.IgnoreCase);
        if (release.Success)
        {
            major = int.Parse(release.Groups["major"].Value);
            var version = release.Groups["version"].Value.Split('.');
            minor = version.Length > 1 && int.TryParse(version[1], out var parsedMinor)
                ? parsedMinor
                : 0;
            names.Add(major == 5 ? "UE5+Release" : "UE4+Release");
        }
        if (Regex.IsMatch(content, @"\+\+\+UE5\+Main\b", RegexOptions.IgnoreCase))
            names.Add("UE5+Main");

        var signatures = new[]
        {
            "Unreal Engine", "UnrealEngine", "/Script/Engine", "/Script/CoreUObject",
            "FEngineLoop", "FPackageName", "CoreUObject", "LogPakFile", "LogIoStore",
            "UObject", "FName"
        };
        foreach (var signature in signatures)
        {
            if (content.Contains(signature, StringComparison.OrdinalIgnoreCase))
                names.Add(signature);
        }
        return names;
    }

    private sealed record UnrealExecutableEvidence(int Major, int Minor);

    private static async Task<UnrealExecutableEvidence?> ScanUnrealExecutablesAsync(
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken)
    {
        foreach (var path in paths.Where(path => path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                var text = string.Join("\n", info.FileDescription, info.InternalName, info.ProductName,
                    info.Comments, info.CompanyName);
                var marker = Regex.Match(text,
                    "\\+\\+UE(?<major>4|5)\\+Release(?:-(?<minor>\\d+)\\.|\\b)",
                    RegexOptions.IgnoreCase);
                if (marker.Success)
                {
                    var minor = marker.Groups["minor"].Success ? int.Parse(marker.Groups["minor"].Value) : 0;
                    return new UnrealExecutableEvidence(int.Parse(marker.Groups["major"].Value), minor);
                }
            }
            catch { }
            var fallbackMarker = await ScanFallbackReleaseMarkerAsync(path, cancellationToken);
            if (fallbackMarker is not null)
            {
                return fallbackMarker;
            }
        }
        await Task.CompletedTask;
        return null;
    }

    private sealed record GodotDetectionResult(int Score, bool HasStrongEvidence, string EngineName, List<string> Evidence);

    private sealed record GodotExeEvidence(string Name, int Points);

    private sealed record GodotExeScanResult(
        string Path,
        int Score,
        bool HasStrongEvidence,
        int Major,
        List<GodotExeEvidence> Evidence);

    private static async Task<GodotExeScanResult?> FindAndScanGodotExecutableAsync(
        string root,
        CancellationToken cancellationToken)
    {
        var candidates = await Task.Run(() => FindGodotExecutableCandidates(root), cancellationToken);
        GodotExeScanResult? best = null;
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await ScanGodotExecutableAsync(candidate, cancellationToken);
            if (result is not null &&
                (best is null || result.Score > best.Score ||
                 (result.Score == best.Score && IsBetterGodotExecutableCandidate(candidate, best.Path, root))))
            {
                best = result;
            }
        }
        return best;
    }

    private static IReadOnlyList<string> FindGodotExecutableCandidates(string root)
    {
        var exes = EnumerateFiles(root, CancellationToken.None)
            .Where(path => path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            .Where(path => !IsIgnoredEnginePath(root, path))
            .Where(path => !IsExcludedUnrealExecutable(path))
            .Where(IsValidPeExecutable)
            .ToList();

        return exes.OrderBy(path =>
        {
            var relative = Path.GetRelativePath(root, path)
                .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            var parent = Path.GetDirectoryName(relative) ?? string.Empty;
            var stem = Path.GetFileNameWithoutExtension(path);
            var siblingPck = Path.Combine(Path.GetDirectoryName(path) ?? root, stem + ".pck");
            if (File.Exists(siblingPck))
                return 0;
            if (string.IsNullOrEmpty(parent))
                return 1;
            return 2;
        }).ThenByDescending(path => new FileInfo(path).Length).ToList();
    }

    private static bool IsBetterGodotExecutableCandidate(string candidate, string other, string root)
    {
        var candidates = FindGodotExecutableCandidates(root);
        var candidateIndex = candidates.ToList().FindIndex(path =>
            string.Equals(path, candidate, StringComparison.OrdinalIgnoreCase));
        var otherIndex = candidates.ToList().FindIndex(path =>
            string.Equals(path, other, StringComparison.OrdinalIgnoreCase));
        return candidateIndex >= 0 && (otherIndex < 0 || candidateIndex < otherIndex);
    }

    private static async Task<GodotExeScanResult?> ScanGodotExecutableAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var signatures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var major = 0;
        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var chunk = new byte[64 * 1024];
            var overlap = new byte[1024];
            var overlapCount = 0;
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var combined = new byte[overlapCount + read];
                Array.Copy(overlap, 0, combined, 0, overlapCount);
                Array.Copy(chunk, 0, combined, overlapCount, read);
                foreach (var content in new[] { Encoding.ASCII.GetString(combined), Encoding.Unicode.GetString(combined) })
                {
                    var version4 = Regex.Match(content, @"Godot Engine v4(?:\.\w+)?",
                        RegexOptions.IgnoreCase);
                    var version3 = Regex.Match(content, @"Godot Engine v3(?:\.\w+)?",
                        RegexOptions.IgnoreCase);
                    if (version4.Success)
                        major = 4;
                    else if (version3.Success)
                        major = 3;

                    if (version4.Success) signatures.Add("Godot Engine v4.");
                    else if (version3.Success) signatures.Add("Godot Engine v3.");

                    var signaturesAndNames = new[]
                    {
                        "Godot Engine", "GodotSharp", "PackedSourcePCK", "godotengine.org",
                        "GDScript", "GDExtension", "GDScriptLanguage", "ProjectSettings",
                        "RenderingServer"
                    };
                    foreach (var signature in signaturesAndNames)
                    {
                        if (signature is "Godot Engine" &&
                            (version4.Success || version3.Success))
                            continue;
                        if (content.Contains(signature, StringComparison.OrdinalIgnoreCase))
                            signatures.Add(signature);
                    }
                    if (ContainsBytes(combined, "GDPC"u8))
                        signatures.Add("GDPC");
                }
                overlapCount = Math.Min(overlap.Length, combined.Length);
                Array.Copy(combined, combined.Length - overlapCount, overlap, 0, overlapCount);
            }
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }

        var evidence = new List<GodotExeEvidence>();
        var score = 0;
        var strongEvidence = false;

        if (IsValidEmbeddedGodotPck(path, out var embeddedMajor))
        {
            strongEvidence = true;
            major = embeddedMajor;
            evidence.Add(new GodotExeEvidence("Verified embedded PCK", 100));
        }
        if (HasPePckSection(path))
        {
            evidence.Add(new GodotExeEvidence("PE section pck", 20));
        }

        foreach (var signature in signatures)
        {
            if (signature == "GDPC" && strongEvidence)
                continue;
            var points = signature switch
            {
                "Godot Engine v4." => 90,
                "Godot Engine v3." => 90,
                "Godot Engine" => 40,
                "GodotSharp" => 30,
                "PackedSourcePCK" => 30,
                "godotengine.org" => 25,
                "GDScript" => 25,
                "GDExtension" => 25,
                "GDScriptLanguage" => 25,
                "ProjectSettings" => 10,
                "RenderingServer" => 10,
                "GDPC" => 5,
                _ => 0
            };
            if (points > 0)
            {
                evidence.Add(new GodotExeEvidence(signature, points));
                if (signature is "Godot Engine v4." or "Godot Engine v3.")
                    strongEvidence = true;
            }
        }

        foreach (var item in evidence)
            score += item.Points;

        if (strongEvidence)
            score = Math.Max(score, 100);
        if (score <= 0)
            return null;
        return new GodotExeScanResult(path, score, strongEvidence, major, evidence);
    }

    private static async Task<GodotDetectionResult> DetectGodotAsync(
        string root,
        IReadOnlyCollection<string> paths,
        int unrealScore,
        CancellationToken cancellationToken)
    {
        var score = 0;
        var strongEvidence = false;
        var engineName = "Godot Engine";
        var evidence = new List<string>();
        var counted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddRule(string name, int points)
        {
            if (counted.Add(name))
            {
                score += points;
                evidence.Add($"{name}: +{points}");
            }
        }

        var exeScan = await FindAndScanGodotExecutableAsync(root, cancellationToken);
        if (exeScan is not null)
        {
            foreach (var exeEvidence in exeScan.Evidence)
                AddRule($"EXE {exeEvidence.Name}", exeEvidence.Points);
            strongEvidence = exeScan.HasStrongEvidence;
            if (exeScan.Major is 3 or 4)
                engineName = $"Godot Engine {exeScan.Major}.x";
            evidence.Insert(0, $"EXE Scan 6.1: {exeScan.Path}");
        }


        var pcks = paths.Where(path => path.EndsWith(".pck", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (pcks.Length > 0)
            AddRule(".pck", 20);

        foreach (var pck in pcks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsValidGodotPck(pck, out var major))
            {
                strongEvidence = true;
                AddRule("Valid GDPC PCK header", 100);
                if (major is 3 or 4)
                    engineName = $"Godot Engine {major}.x";
            }
        }
        foreach (var exe in paths.Where(path => path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((exeScan is null || !exeScan.HasStrongEvidence) &&
                IsValidEmbeddedGodotPck(exe, out var major))
            {
                strongEvidence = true;
                AddRule("Verified PCK embedded in EXE", 100);
                if (major is 3 or 4)
                    engineName = $"Godot Engine {major}.x";
            }
            if ((exeScan is null || exeScan.Score < GodotMinimumScore) &&
                ExeContainsGodotSignature(exe))
            {
                AddRule("Godot Engine signature in EXE", 40);
                strongEvidence = true;
            }
        }
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (name.Equals("project.godot", StringComparison.OrdinalIgnoreCase))
            {
                strongEvidence = true;
                AddRule("project.godot", 80);
                if (TryReadProjectGodot(path, out var major) && major is 3 or 4)
                    engineName = $"Godot Engine {major}.x";
            }
            else if (name.Equals("project.binary", StringComparison.OrdinalIgnoreCase))
            {
                strongEvidence = true;
                AddRule("project.binary", 60);
            }
            else if (name.Equals("GodotSharp.dll", StringComparison.OrdinalIgnoreCase))
            {
                strongEvidence = true;
                AddRule("GodotSharp.dll", 60);
            }
            else if (name.EndsWith(".gdc", StringComparison.OrdinalIgnoreCase)) AddRule(".gdc", 15);
            else if (name.EndsWith(".tscn", StringComparison.OrdinalIgnoreCase)) AddRule(".tscn", 15);
            else if (name.EndsWith(".gd", StringComparison.OrdinalIgnoreCase)) AddRule(".gd", 10);
            else if (name.EndsWith(".tres", StringComparison.OrdinalIgnoreCase)) AddRule(".tres", 10);
            else if (name.Equals("override.cfg", StringComparison.OrdinalIgnoreCase)) AddRule("override.cfg", 5);
        }

        var folderNames = paths.Select(Path.GetDirectoryName)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .SelectMany(path => RelativeSegments(root, path!))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (folderNames.Contains("GodotSharp")) AddRule("GodotSharp folder", 30);
        if (folderNames.Contains(".godot")) AddRule(".godot folder", 30);
        if (folderNames.Contains(".mono")) AddRule(".mono folder", 15);
        if (folderNames.Contains(".import")) AddRule(".import folder", 10);
        if (folderNames.Contains("addons")) AddRule("addons folder", 5);

        await Task.CompletedTask;
        return new GodotDetectionResult(score, strongEvidence, engineName, evidence);
    }

    private static bool IsValidGodotPck(string path, out int major)
    {
        major = 0;
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length < 32)
                return false;
            Span<byte> header = stackalloc byte[32];
            if (stream.Read(header) < header.Length ||
                !header[..4].SequenceEqual("GDPC"u8))
                return false;
            var format = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            major = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(header[8..]));
            var minor = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(header[12..]));
            var patch = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(header[16..]));
            return format is >= 1 and <= 16 &&
                   major is 3 or 4 &&
                   minor is >= 0 and <= 100 &&
                   patch is >= 0 and <= 100;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (OverflowException) { return false; }
    }

    private static bool IsValidEmbeddedGodotPck(string exePath, out int major)
    {
        major = 0;
        try
        {
            using var stream = File.OpenRead(exePath);
            if (stream.Length < 32)
                return false;
            var chunk = new byte[64 * 1024];
            var overlap = new byte[31];
            var overlapCount = 0;
            int read;
            while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
            {
                var combined = new byte[overlapCount + read];
                Array.Copy(overlap, 0, combined, 0, overlapCount);
                Array.Copy(chunk, 0, combined, overlapCount, read);
                for (var i = 0; i <= combined.Length - 32; i++)
                {
                    if (!combined.AsSpan(i, 4).SequenceEqual("GDPC"u8))
                        continue;
                    var format = BinaryPrimitives.ReadUInt32LittleEndian(combined.AsSpan(i + 4, 4));
                    var candidateMajor = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(combined.AsSpan(i + 8, 4)));
                    var minor = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(combined.AsSpan(i + 12, 4)));
                    var patch = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(combined.AsSpan(i + 16, 4)));
                    if (format is >= 1 and <= 16 &&
                        candidateMajor is 3 or 4 &&
                        minor is >= 0 and <= 100 &&
                        patch is >= 0 and <= 100)
                    {
                        major = candidateMajor;
                        return true;
                    }
                }
                overlapCount = Math.Min(31, combined.Length);
                Array.Copy(combined, combined.Length - overlapCount, overlap, 0, overlapCount);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (OverflowException) { }
        return false;
    }

    private static bool HasPePckSection(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var peReader = new PEReader(stream, PEStreamOptions.Default);
            foreach (var section in peReader.PEHeaders.SectionHeaders)
            {
                if (section.Name.Contains("pck", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch (BadImageFormatException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return false;
    }

    private static bool ContainsBytes(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
        if (needle.Length == 0)
            return true;
        for (var i = 0; i <= haystack.Length - needle.Length; i++)
        {
            if (haystack[i..(i + needle.Length)].SequenceEqual(needle))
                return true;
        }
        return false;
    }

    private static bool ExeContainsGodotSignature(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var chunk = new byte[64 * 1024];
            var overlap = new byte[16];
            var overlapCount = 0;
            int read;
            while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
            {
                var combined = new byte[overlapCount + read];
                Array.Copy(overlap, 0, combined, 0, overlapCount);
                Array.Copy(chunk, 0, combined, overlapCount, read);
                var text = Encoding.ASCII.GetString(combined);
                if (text.Contains("Godot Engine", StringComparison.OrdinalIgnoreCase) ||
                    DecodeUtf16(combined).Contains("Godot Engine", StringComparison.OrdinalIgnoreCase))
                    return true;
                overlapCount = Math.Min(overlap.Length, combined.Length);
                Array.Copy(combined, combined.Length - overlapCount, overlap, 0, overlapCount);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return false;
    }

    private static bool TryReadProjectGodot(string path, out int major)
    {
        major = 0;
        try
        {
            if (new FileInfo(path).Length > 2 * 1024 * 1024)
                return false;
            var text = File.ReadAllText(path);
            var match = Regex.Match(text, @"config_version\s*=\s*(\d+)", RegexOptions.IgnoreCase);
            if (match.Success)
            {
                major = int.Parse(match.Groups[1].Value) >= 5 ? 4 : 3;
                return true;
            }
            if (text.Contains("Godot_v4", StringComparison.OrdinalIgnoreCase)) major = 4;
            else if (text.Contains("Godot_v3", StringComparison.OrdinalIgnoreCase)) major = 3;
            return major != 0;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static async Task<UnrealExecutableEvidence?> ScanFallbackReleaseMarkerAsync(
        string path,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var chunk = new byte[64 * 1024];
            var overlap = new byte[512];
            var overlapCount = 0;
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var combined = new byte[overlapCount + read];
                Array.Copy(overlap, 0, combined, 0, overlapCount);
                Array.Copy(chunk, 0, combined, overlapCount, read);
                foreach (var content in new[]
                         {
                             Encoding.ASCII.GetString(combined),
                             Encoding.Unicode.GetString(combined)
                         })
                {
                    var match = Regex.Match(content,
                        "\\+\\+UE(?<major>4|5)\\+Release(?:-(?<minor>\\d+)\\.|\\b)",
                        RegexOptions.IgnoreCase);
                    if (match.Success)
                    {
                        var minor = match.Groups["minor"].Success
                            ? int.Parse(match.Groups["minor"].Value)
                            : 0;
                        return new UnrealExecutableEvidence(
                            int.Parse(match.Groups["major"].Value),
                            minor);
                    }
                }
                overlapCount = Math.Min(overlap.Length, combined.Length);
                Array.Copy(combined, combined.Length - overlapCount, overlap, 0, overlapCount);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    private static string DecodeUtf16(byte[] bytes) =>
        bytes.Length >= 2 ? Encoding.Unicode.GetString(bytes) : string.Empty;

    private static bool IsValidPak(string path)
    {
        try
        {
            if (!path.EndsWith(".pak", StringComparison.OrdinalIgnoreCase))
                return false;
            var length = new FileInfo(path).Length;
            if (length < 32)
                return false;
            using var stream = File.OpenRead(path);
            var head = new byte[4];
            if (stream.Read(head, 0, head.Length) != head.Length)
                return false;
            if (ContainsPakMagic(head))
                return true;
            stream.Seek(-64, SeekOrigin.End);
            var footer = new byte[64];
            var footerRead = stream.Read(footer, 0, footer.Length);
            return ContainsPakMagic(footer.AsSpan(0, footerRead));
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static bool ContainsPakMagic(ReadOnlySpan<byte> bytes)
    {
        for (var i = 0; i <= bytes.Length - 4; i++)
        {
            var magic = BinaryPrimitives.ReadUInt32LittleEndian(bytes[i..]);
            if (magic == 0x5A6F12E1)
                return true;
        }
        return false;
    }

    private static bool IsValidIoStorePair(string utoc, string ucas)
    {
        try
        {
            if (new FileInfo(utoc).Length < 24 || new FileInfo(ucas).Length < 16)
                return false;
            using var stream = File.OpenRead(utoc);
            Span<byte> header = stackalloc byte[24];
            if (stream.Read(header) < header.Length)
                return false;
            var magic = BinaryPrimitives.ReadUInt32LittleEndian(header);
            return magic != 0 && magic != 0xFFFFFFFF;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static bool IsValidPlugin(string path)
    {
        try
        {
            if (new FileInfo(path).Length > 2 * 1024 * 1024)
                return false;
            using var stream = File.OpenRead(path);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            return root.TryGetProperty("FileVersion", out _) ||
                   root.TryGetProperty("Modules", out _) ||
                   root.TryGetProperty("Name", out _);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (JsonException) { return false; }
    }

    private static bool HasShippingExecutableName(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        return name.EndsWith("-Win64-Shipping", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasDirectorySequence(string path, string root, params string[] names)
    {
        try
        {
            var fullPath = Path.GetFullPath(path);
            var directory = File.Exists(fullPath) ? Path.GetDirectoryName(fullPath) ?? fullPath : fullPath;
            var relative = Path.GetRelativePath(root, directory);
            if (relative.StartsWith("..", StringComparison.Ordinal))
                return false;
            var segments = RelativeSegments(root, directory).ToArray();
            for (var start = 0; start <= segments.Length - names.Length; start++)
            {
                var matches = true;
                for (var i = 0; i < names.Length; i++)
                {
                    if (!segments[start + i].Equals(names[i], StringComparison.OrdinalIgnoreCase))
                    {
                        matches = false;
                        break;
                    }
                }
                if (matches)
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static IEnumerable<string> RelativeSegments(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        if (relative.StartsWith("..", StringComparison.Ordinal))
            return [];
        return relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
    }

    private static bool IsIgnoredEnginePath(string root, string path)
    {
        foreach (var segment in RelativeSegments(root, path))
        {
            if (segment.Equals("Mods", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals("Mod", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals("Backup", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals("Backups", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals("Tools", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals("Tool", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals("ExternalTools", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals("Editor", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals(".git", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private sealed record EngineCacheEntry(
        EngineDetectionResult Result,
        string Fingerprint,
        DateTimeOffset CachedAt);

    private static string CreateCacheKey(string root)
    {
        var normalized = Path.GetFullPath(root).TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized + "|" + DetectionRulesVersion));
        return Convert.ToHexString(hash);
    }

    private static string? CreateFingerprint(string root)
    {
        try
        {
            var entries = new List<(string Path, bool IsDirectory)>();
            foreach (var path in EnumerateFiles(
                         root,
                         CancellationToken.None,
                         failOnAccessErrors: true))
            {
                if (entries.Count >= MaximumFingerprintEntries)
                    return null;
                entries.Add((path, false));
            }

            foreach (var path in EnumerateDirectoriesSafe(root, failOnAccessErrors: true))
            {
                if (entries.Count >= MaximumFingerprintEntries)
                    return null;
                entries.Add((path, true));
            }

            entries.Sort((left, right) =>
                StringComparer.OrdinalIgnoreCase.Compare(left.Path, right.Path));
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var entry in entries)
            {
                FileSystemInfo info = entry.IsDirectory
                    ? new DirectoryInfo(entry.Path)
                    : new FileInfo(entry.Path);
                info.Refresh();
                if (!info.Exists)
                    return null;

                var length = info is FileInfo file ? file.Length : 0;
                var kind = entry.IsDirectory ? "Directory" : "File";
                var text = $"{DetectionRulesVersion}|{kind}|{entry.Path}|{length}|{info.LastWriteTimeUtc.Ticks}";
                hash.AppendData(Encoding.UTF8.GetBytes(text));
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or System.Security.SecurityException)
        {
            return null;
        }
    }

    private bool TryReadCache(string root, string cacheKey, out EngineDetectionResult result)
    {
        result = null!;
        var fingerprint = CreateFingerprint(root);
        if (fingerprint is null)
            return false;
        if (MemoryCache.TryGetValue(cacheKey, out var memory) &&
            memory.Fingerprint == fingerprint &&
            DateTimeOffset.UtcNow - memory.CachedAt < TimeSpan.FromHours(24))
        {
            result = memory.Result;
            return true;
        }
        try
        {
            var cacheDirectory = RelayAuxiliaryDirectory("EngineDetectionCache");
            var cachePath = Path.Combine(cacheDirectory, cacheKey + ".json");
            if (!File.Exists(cachePath))
                return false;
            var disk = JsonSerializer.Deserialize<EngineCacheEntry>(File.ReadAllText(cachePath));
            if (disk is null || disk.Fingerprint != fingerprint ||
                DateTimeOffset.UtcNow - disk.CachedAt >= TimeSpan.FromHours(24))
                return false;
            MemoryCache[cacheKey] = disk;
            result = disk.Result;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void WriteCache(string root, string cacheKey, EngineDetectionResult result)
    {
        try
        {
            var cacheDirectory = RelayAuxiliaryDirectory("EngineDetectionCache");
            Directory.CreateDirectory(cacheDirectory);
            var fingerprint = CreateFingerprint(root);
            if (fingerprint is null)
                return;
            var entry = new EngineCacheEntry(result, fingerprint, DateTimeOffset.UtcNow);
            MemoryCache[cacheKey] = entry;
            File.WriteAllText(
                Path.Combine(cacheDirectory, cacheKey + ".json"),
                JsonSerializer.Serialize(entry));
        }
        catch { }
    }

    private void WriteDiagnostic(
        string root,
        EngineDetectionResult result,
        IReadOnlyCollection<string> paths,
        IReadOnlyCollection<string> evidence)
    {
        try
        {
            var logDirectory = RelayAuxiliaryDirectory("logs");
            Directory.CreateDirectory(logDirectory);
            var lines = new List<string>
            {
                $"[{DateTimeOffset.UtcNow:O}] Scan: {root}",
                $"Result: {result.Status} | Engine: {result.EngineName} | Score: {result.Score}",
                $"UE: {result.UnrealScore} | GE: {result.GodotScore} | UN: {result.UnityScore} | " +
                $"Runtime: {result.UnityRuntime ?? "Unknown"} | Architecture: {result.Architecture ?? "Unknown"} | " +
                $"Version: {result.EngineVersion ?? "Unknown"} | DeepScan: {result.DeepScanRequired}",
                "Evidence:"
            };
            lines.AddRange(evidence.Select(item => $"  - {item}"));
            lines.Add("Found relevant files:");
            lines.AddRange(paths.Take(500).Select(path => $"  - {path}"));
            File.AppendAllLines(Path.Combine(logDirectory, "engine-detection.log"), lines);
        }
        catch { }
    }
}
