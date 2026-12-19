using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Relay.Core.Models;
using Relay.Infrastructure.Database;
using Relay.Infrastructure.Storage;
using Relay.Tests.Infrastructure;
using Relay.Tests.Interface;
using Xunit.Abstractions;

internal static class Program
{
    private const string GuestRoot = @"C:\RelayTestLab";
    private const long MaximumFileBytes = 16L * 1024 * 1024 * 1024;
    private const long MaximumSetBytes = 30L * 1024 * 1024 * 1024;
    private const int MaximumArchiveEntries = 50_000;
    private static string? _statusPath;
    private static string? _cancelPath;
    private static string? _currentRunId;
    private static string? _auditBatch;
    private static string? _cotlImportRunId;
    private static readonly Regex RunIdPattern = new(
        "^Relay1640-\\d{8}-\\d{6}-[a-f0-9]{8}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Console.Error.WriteLine("The scenario runner requires Windows x64.");
            return 2;
        }

        Dictionary<string, string> options;
        try
        {
            options = ParseArguments(args);
        }
        catch (ArgumentException exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 2;
        }

        var currentRunId = options["--run-id"];
        var reportPath = Path.GetFullPath(options["--report"]);
        var expectedReportPath = Path.GetFullPath(Path.Combine(
            GuestRoot,
            "Runs",
            currentRunId,
            "reports",
            "offline-suite-report.json"));
        if (!string.Equals(reportPath, expectedReportPath, StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("Report path must be inside the fixed run-specific RelayTestLab folder.");
            return 2;
        }

        _currentRunId = currentRunId;
        var reportDirectory = Path.GetDirectoryName(reportPath)!;
        _statusPath = Path.Combine(reportDirectory, "offline-suite-status.json");
        _cancelPath = Path.Combine(reportDirectory, "cancel.request");
        var results = new List<ScenarioResult>();
        WriteStatus("RUNNING", "Starting fixed Offline16_4 suite.", results);
        var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var principal = new System.Security.Principal.WindowsPrincipal(identity);
        if (principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
        {
            results.Add(new ScenarioResult(
                "Guest runner privilege check",
                "BLOCKED",
                "The guest runner must run as a non-administrator account.",
                null));
            await WriteReportAsync(reportPath, "BLOCKED", currentRunId, new Dictionary<string, string>(), results);
            WriteStatus("BLOCKED", "Guest runner must be non-administrator.", results);
            return 3;
        }

        var assetRoots = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SHIELD"] = Path.Combine(GuestRoot, "TestInputs", "SHIELD", options["--shield-run"]),
            ["WALKI"] = Path.Combine(GuestRoot, "TestInputs", "WALKI", options["--walki-run"]),
            ["UPDATES"] = Path.Combine(GuestRoot, "TestInputs", "UPDATES", options["--updates-run"])
        };

        await RunStepAsync(results, "Validate audit batch", async () =>
        {
            var path = Path.Combine(AppContext.BaseDirectory, "audit-batch.json");
            if (new FileInfo(path).Length > 4096)
                throw new InvalidDataException("Audit batch configuration exceeds 4 KiB.");
            var configuration = JsonSerializer.Deserialize<AuditBatch>(
                await File.ReadAllTextAsync(path, Encoding.UTF8));
            if (configuration?.Batch is not ("Resources" or "Operations" or "Safety" or "ShieldFlow" or "Analysis" or "ConnectOffline" or "UpdateSafety" or "Engines" or "Integrity" or "Presentation" or "Recovery" or "Storage" or "CotlStatic" or "CotlImport" or "CotlCheck" or "CotlResolve" or "CotlUpdate" or "CotlPlan" or "CotlLoader" or "LaunchPreparation"))
                throw new InvalidDataException("Unsupported audit batch.");
            if (configuration.Batch is "CotlStatic" or "CotlImport" or "CotlCheck" or "CotlResolve" or "CotlUpdate" or "CotlPlan" or "CotlLoader")
            {
                if (configuration.CotlAssetRunId is null || !RunIdPattern.IsMatch(configuration.CotlAssetRunId))
                    throw new InvalidDataException("COTL tests require a valid staged COTL RunId.");
                assetRoots["COTL"] = Path.Combine(GuestRoot, "TestInputs", "COTL", configuration.CotlAssetRunId);
            }
            if (configuration.Batch is "CotlCheck" or "CotlResolve" or "CotlUpdate" or "CotlPlan" or "CotlLoader")
            {
                if (configuration.CotlImportRunId is null || !RunIdPattern.IsMatch(configuration.CotlImportRunId))
                    throw new InvalidDataException("CotlCheck requires a valid CotlImport RunId.");
                _cotlImportRunId = configuration.CotlImportRunId;
            }
            _auditBatch = configuration.Batch;
        });

        foreach (var (assetSet, assetRoot) in assetRoots)
        {
            if (CancellationRequested())
            {
                results.Add(new ScenarioResult("Cancellation", "CANCELLED", "Stop requested between scenario steps.", null));
                break;
            }
            await RunStepAsync(
                results,
                $"Validate staged {assetSet} asset manifest and hashes",
                () => ValidateAssetSetAsync(assetSet, assetRoot));
        }

        if (results.All(result => result.Outcome == "PASS"))
        {
            if (_auditBatch == "Resources")
            {
                if (!CancellationRequested())
                    await ValidateShieldFixtureAsync(results, assetRoots["SHIELD"], currentRunId);
                if (!CancellationRequested())
                    ValidateWalkiFixtures(results, assetRoots["WALKI"]);
                if (!CancellationRequested())
                    ValidateUpdateFixtures(results, assetRoots["UPDATES"]);
                if (!CancellationRequested())
                    await RunRelayRegressionTestsAsync(results);
            }
            else if (_auditBatch == "Operations" && !CancellationRequested())
            {
                await RunOperationsRegressionTestsAsync(results);
            }
            else if (_auditBatch == "Safety" && !CancellationRequested())
            {
                await RunSafetyRegressionTestsAsync(results);
            }
            else if (_auditBatch == "ShieldFlow" && !CancellationRequested())
            {
                await RunShieldFlowRegressionTestsAsync(results);
            }
            else if (_auditBatch == "Analysis" && !CancellationRequested())
            {
                await RunAnalysisRegressionTestsAsync(results);
            }
            else if (_auditBatch == "ConnectOffline" && !CancellationRequested())
            {
                await RunConnectOfflineRegressionTestsAsync(results);
            }
            else if (_auditBatch == "UpdateSafety" && !CancellationRequested())
            {
                await RunUpdateSafetyRegressionTestsAsync(results);
            }
            else if (_auditBatch == "Engines" && !CancellationRequested())
            {
                await RunEngineRegressionTestsAsync(results);
            }
            else if (_auditBatch == "Integrity" && !CancellationRequested())
            {
                await RunIntegrityRegressionTestsAsync(results);
            }
            else if (_auditBatch == "Presentation" && !CancellationRequested())
            {
                await RunPresentationRegressionTestsAsync(results);
            }
            else if (_auditBatch == "Recovery" && !CancellationRequested())
            {
                await RunRecoveryRegressionTestsAsync(results);
            }
            else if (_auditBatch == "Storage" && !CancellationRequested())
            {
                await RunStorageRegressionTestsAsync(results);
            }
            else if (_auditBatch == "CotlStatic" && !CancellationRequested())
            {
                await RunCotlStaticTestsAsync(results, assetRoots["COTL"], currentRunId);
            }
            else if (_auditBatch == "CotlImport" && !CancellationRequested())
            {
                await RunCotlImportTestsAsync(results, assetRoots["COTL"], currentRunId);
            }
            else if (_auditBatch == "CotlCheck" && !CancellationRequested())
            {
                await RunCotlCheckTestsAsync(results, assetRoots["COTL"], currentRunId, _cotlImportRunId!);
            }
            else if (_auditBatch == "CotlResolve" && !CancellationRequested())
            {
                await RunCotlCheckTestsAsync(results, assetRoots["COTL"], currentRunId, _cotlImportRunId!, assetRoots["UPDATES"]);
            }
            else if (_auditBatch == "CotlUpdate" && !CancellationRequested())
            {
                await RunCotlCheckTestsAsync(results, assetRoots["COTL"], currentRunId, _cotlImportRunId!);
            }
            else if (_auditBatch == "CotlPlan" && !CancellationRequested())
            {
                await RunCotlCheckTestsAsync(results, assetRoots["COTL"], currentRunId, _cotlImportRunId!);
            }
            else if (_auditBatch == "CotlLoader" && !CancellationRequested())
            {
                await RunCotlCheckTestsAsync(results, assetRoots["COTL"], currentRunId, _cotlImportRunId!, assetRoots["UPDATES"]);
            }
            else if (_auditBatch == "LaunchPreparation" && !CancellationRequested())
            {
                await RunStepAsync(results, "Verify Relay launch payload is present", () =>
                {
                    foreach (var name in new[] { "Relay.App.exe", "Relay.App.dll", "Relay.App.runtimeconfig.json" })
                        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, name)))
                            throw new FileNotFoundException($"Required Relay launch file is missing: {name}");
                    return Task.CompletedTask;
                });
            }
        }

        var outcome = results.Any(result => result.Outcome == "FAIL")
            ? "FAIL"
            : results.Any(result => result.Outcome == "BLOCKED")
                ? "BLOCKED"
                : CancellationRequested() || results.Any(result => result.Outcome == "CANCELLED")
                    ? "CANCELLED"
                : "PASS";
        await WriteReportAsync(reportPath, outcome, currentRunId, assetRoots, results);
        WriteStatus(outcome, "Suite completed.", results);
        Console.WriteLine($"Result: {outcome}; passed={results.Count(result => result.Outcome == "PASS")}; " +
                          $"failed={results.Count(result => result.Outcome == "FAIL")}; " +
                          $"blocked={results.Count(result => result.Outcome == "BLOCKED")}; report={reportPath}");
        return outcome switch
        {
            "PASS" => 0,
            "BLOCKED" => 3,
            "CANCELLED" => 4,
            _ => 1
        };
    }

    private static async Task WriteReportAsync(
        string reportPath,
        string outcome,
        string runId,
        IReadOnlyDictionary<string, string> assetRoots,
        IReadOnlyList<ScenarioResult> results)
    {
        var report = new ScenarioReport(
            outcome,
            "Offline16_4",
            runId,
            _auditBatch,
            assetRoots,
            results,
            DateTimeOffset.UtcNow);
        Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
        await File.WriteAllTextAsync(
            reportPath,
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
    }

    private static bool CancellationRequested() =>
        _cancelPath is not null && File.Exists(_cancelPath);

    private static void WriteStatus(string result, string currentStep, IReadOnlyList<ScenarioResult> results)
    {
        if (_statusPath is null || _currentRunId is null)
            return;
        var status = new ScenarioStatus(
            result,
            _currentRunId,
            Environment.ProcessId,
            currentStep,
            results.Count,
            DateTimeOffset.UtcNow);
        var temporaryPath = _statusPath + ".tmp";
        File.WriteAllText(
            temporaryPath,
            JsonSerializer.Serialize(status, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
        File.Move(temporaryPath, _statusPath, true);
    }

    private static Dictionary<string, string> ParseArguments(string[] args)
    {
        string[] allowed =
        [
            "--suite",
            "--run-id",
            "--shield-run",
            "--walki-run",
            "--updates-run",
            "--report"
        ];
        if (args.Length != allowed.Length * 2)
            throw new ArgumentException("Expected exactly the fixed Offline16_4 suite and its run identifiers.");

        var parsed = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < args.Length; index += 2)
        {
            if (!allowed.Contains(args[index], StringComparer.Ordinal) ||
                !parsed.TryAdd(args[index], args[index + 1]))
            {
                throw new ArgumentException("Unsupported or duplicate scenario runner argument.");
            }
        }

        if (parsed.Count != allowed.Length ||
            parsed["--suite"] != "Offline16_4" ||
            new[] { parsed["--run-id"], parsed["--shield-run"], parsed["--walki-run"], parsed["--updates-run"] }
                .Any(id => !RunIdPattern.IsMatch(id)))
        {
            throw new ArgumentException("Scenario suite or run identifier is invalid.");
        }

        return parsed;
    }

    private static async Task ValidateAssetSetAsync(string assetSet, string assetRoot)
    {
        var canonicalRoot = Path.GetFullPath(assetRoot);
        var expectedPrefix = Path.GetFullPath(Path.Combine(GuestRoot, "TestInputs", assetSet)) + Path.DirectorySeparatorChar;
        if (!canonicalRoot.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Staged asset path escaped its fixed guest directory.");

        EnsureNoReparsePoints(Path.Combine(GuestRoot, "TestInputs"));
        EnsureNoReparsePoints(canonicalRoot);
        var manifestPath = Path.Combine(canonicalRoot, "_relay-testlab-manifest.json");
        var manifest = JsonSerializer.Deserialize<AssetManifest>(
            await File.ReadAllTextAsync(manifestPath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Staged asset manifest is empty.");
        if (manifest.FormatVersion != 1 ||
            !string.Equals(manifest.TestAssetSet, assetSet, StringComparison.Ordinal) ||
            manifest.FileCount != manifest.Files.Count ||
            manifest.Files.Count is 0 or > MaximumArchiveEntries)
        {
            throw new InvalidDataException("Staged asset manifest metadata is invalid.");
        }

        long totalBytes = 0;
        var expectedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.GetFullPath(manifestPath)
        };
        foreach (var entry in manifest.Files)
        {
            var relativePath = entry.Path.Replace('\\', Path.DirectorySeparatorChar)
                .Replace('/', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(relativePath) ||
                relativePath.Split(Path.DirectorySeparatorChar).Any(part => part is "." or "..") ||
                relativePath.Contains(':'))
            {
                throw new InvalidDataException($"Unsafe staged manifest path: '{entry.Path}'.");
            }

            var filePath = Path.GetFullPath(Path.Combine(canonicalRoot, relativePath));
            if (!filePath.StartsWith(canonicalRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !expectedFiles.Add(filePath))
            {
                throw new InvalidDataException($"Duplicate or escaping staged asset path: '{entry.Path}'.");
            }

            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length != entry.Length || info.Length > MaximumFileBytes)
                throw new InvalidDataException($"Staged asset size is invalid: '{entry.Path}'.");

            totalBytes = checked(totalBytes + info.Length);
            if (totalBytes > MaximumSetBytes)
                throw new InvalidDataException("Staged asset set exceeds the 30 GiB limit.");

            byte[] hashBytes;
            await using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                hashBytes = await SHA256.HashDataAsync(stream);
            var hash = Convert.ToHexString(hashBytes);
            if (!string.Equals(hash, entry.SHA256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Staged asset SHA-256 mismatch: '{entry.Path}'.");

            var extension = Path.GetExtension(filePath).ToLowerInvariant();
            var isCotlGameBinary = assetSet == "COTL" &&
                filePath.StartsWith(Path.Combine(canonicalRoot, "Game") + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase) &&
                extension is ".exe" or ".dll";
            if (!isCotlGameBinary && extension is
                ".exe" or ".dll" or ".com" or ".bat" or ".cmd" or ".ps1" or ".msi")
            {
                throw new InvalidDataException($"Executable content is not allowed in staged fixtures: '{entry.Path}'.");
            }
        }

        var actualFiles = Directory.GetFiles(canonicalRoot, "*", SearchOption.AllDirectories)
            .Select(Path.GetFullPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!actualFiles.SetEquals(expectedFiles))
            throw new InvalidDataException("Staged asset directory contains missing or unmanifested files.");
    }

    private static async Task ValidateShieldFixtureAsync(List<ScenarioResult> results, string assetRoot, string runId)
    {
        const string stepName = "SHIELD clean-archive scan in isolated guest data";
        try
        {
            var cleanArchive = Path.Combine(assetRoot, "Archives", "shield-clean-fixture.zip");
            ValidateZipWithoutExtraction(cleanArchive, 2_000);

            var isolatedData = Path.Combine(GuestRoot, "Runs", runId, "isolated-data", "shield");
            var paths = new AppDataPaths(isolatedData);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var shield = new RelayShieldService(paths);
            var status = await shield.GetStatusAsync();
            if (!status.IsAvailable || !status.IsEnabled || !status.IsRealTimeProtectionEnabled)
            {
                results.Add(new ScenarioResult(
                    stepName,
                    "BLOCKED",
                    "Microsoft Defender is unavailable or protection is not enabled; settings were not changed.",
                    null));
                return;
            }

            var scan = await shield.ScanAsync(cleanArchive);
            if (!string.Equals(scan.Status, "CLEAN", StringComparison.Ordinal))
                throw new InvalidOperationException($"Synthetic clean archive was not CLEAN: {scan.Status}.");
            results.Add(new ScenarioResult(
                stepName,
                "PASS",
                $"status={scan.Status}; sha256={scan.Sha256}; signature={scan.AntivirusSignatureVersion ?? "unknown"}",
                null));
        }
        catch (Exception exception)
        {
            results.Add(new ScenarioResult(stepName, "FAIL", exception.Message, exception.ToString()));
        }
    }

    private static void ValidateWalkiFixtures(List<ScenarioResult> results, string assetRoot)
    {
        RunStep(results, "WALKI Godot PCK, Unity resource ZIP, duplicate and corrupt fixture checks", () =>
        {
            var godotPath = Path.Combine(assetRoot, "Fixtures", "walki-godot-pck-fixture.zip");
            var godotEntries = ValidateZipWithoutExtraction(godotPath, 2_000);
            using (var archive = ZipFile.OpenRead(godotPath))
            using (var stream = archive.GetEntry("sample.pck")?.Open()
                   ?? throw new InvalidDataException("Godot fixture has no PCK entry."))
            {
                Span<byte> magic = stackalloc byte[4];
                stream.ReadExactly(magic);
                if (!magic.SequenceEqual("GDPC"u8))
                    throw new InvalidDataException("Synthetic PCK header is not GDPC.");
            }

            var duplicatePath = Path.Combine(assetRoot, "Fixtures", "walki-duplicate-paths-fixture.zip");
            var duplicateEntries = ValidateZipWithoutExtraction(duplicatePath, 2_000);
            if (duplicateEntries.GroupBy(entry => entry, StringComparer.OrdinalIgnoreCase).All(group => group.Count() == 1))
                throw new InvalidDataException("Duplicate-path fixture did not contain a duplicate entry.");

            var corruptPath = Path.Combine(assetRoot, "Fixtures", "walki-malformed-container.zip");
            EnsureInvalidZip(corruptPath);
            ValidateZipWithoutExtraction(
                Path.Combine(assetRoot, "Fixtures", "walki-unity-resource-fixture.zip"),
                2_000);
            _ = godotEntries;
        });
    }

    private static void ValidateUpdateFixtures(List<ScenarioResult> results, string assetRoot)
    {
        RunStep(results, "UPDATES current/proposed archive pair and negative fixtures", () =>
        {
            var currentPath = Path.Combine(assetRoot, "Current", "relay-current.zip");
            var proposedPath = Path.Combine(assetRoot, "Proposed", "relay-proposed.zip");
            var current = ReadZipEntry(currentPath, "Mods/RelayFixture/config.json");
            var proposed = ReadZipEntry(proposedPath, "Mods/RelayFixture/config.json");
            if (current.SequenceEqual(proposed))
                throw new InvalidDataException("Current and proposed fixture contents must differ.");

            var newPath = Path.Combine(assetRoot, "Fixtures", "relay-new-path.zip");
            _ = ValidateZipWithoutExtraction(newPath, 2_000);
            var duplicatePath = Path.Combine(assetRoot, "Fixtures", "relay-duplicate-paths.zip");
            var duplicateEntries = ValidateZipWithoutExtraction(duplicatePath, 2_000);
            if (duplicateEntries.GroupBy(entry => entry, StringComparer.OrdinalIgnoreCase).All(group => group.Count() == 1))
                throw new InvalidDataException("Update duplicate-path fixture did not contain duplicate entries.");
            EnsureInvalidZip(Path.Combine(assetRoot, "Fixtures", "relay-malformed.zip"));
        });
    }

    private static async Task RunRelayRegressionTestsAsync(List<ScenarioResult> results)
    {
        var shield = new InfrastructureTests();
        await RunStepAsync(results, nameof(InfrastructureTests.RelayShield_UsesPersistentShieldDatabaseAndMigratesLegacyHistory),
            shield.RelayShield_UsesPersistentShieldDatabaseAndMigratesLegacyHistory);

        var godot = new ModConflictGodotTests();
        await RunStepAsync(results, "GodotPck_DetectsDifferentAndSharedResources(4)",
            () => godot.GodotPck_DetectsDifferentAndSharedResources(4));
        await RunStepAsync(results, nameof(ModConflictGodotTests.GodotPck_CorruptPackageProducesUnknownIndexRecord),
            godot.GodotPck_CorruptPackageProducesUnknownIndexRecord);
        await RunStepAsync(results, nameof(ModConflictGodotTests.GodotScripts_DetectOnlyOverridesAndKeepCompatibleHooksSeparate),
            godot.GodotScripts_DetectOnlyOverridesAndKeepCompatibleHooksSeparate);

        var unreal = new ModConflictUnrealTests();
        await RunStepAsync(results, nameof(ModConflictUnrealTests.UnrealArchive_DetectsAssetsPluginsAndIniConflictsConservatively),
            unreal.UnrealArchive_DetectsAssetsPluginsAndIniConflictsConservatively);
        await RunStepAsync(results, nameof(ModConflictUnrealTests.UnrealIni_OnlyComparesKeysWithinTheSameSection),
            unreal.UnrealIni_OnlyComparesKeysWithinTheSameSection);
        await RunStepAsync(results, nameof(ModConflictUnrealTests.UnrealPakAndUtocIncompleteDataRemainUnknown),
            unreal.UnrealPakAndUtocIncompleteDataRemainUnknown);

        var unity = new ModConflictUnityTests();
        await RunStepAsync(results, nameof(ModConflictUnityTests.UnityEmptyArchiveDllRemainsUnknown),
            unity.UnityEmptyArchiveDllRemainsUnknown);
        await RunStepAsync(results, nameof(ModConflictUnityTests.UnityAssetsAndConfigProduceConservativeConflicts),
            unity.UnityAssetsAndConfigProduceConservativeConflicts);
        await RunStepAsync(results, nameof(ModConflictUnityTests.UnityBrokenDllRemainsUnknownAndDisabledPotentialIsSeparated),
            unity.UnityBrokenDllRemainsUnknownAndDisabledPotentialIsSeparated);

        var updates = new ModUpdateApplyTests();
        await RunStepAsync(results, "StagedNestedPckResourcesArePreviewedWithoutPersisting",
            () => updates.StagedNestedPckResourcesArePreviewedWithoutPersisting(4, false, true));
        await RunStepAsync(results, "StagedNestedIoStoreUsesOnlyUniqueBoundedPairs(complete)",
            () => updates.StagedNestedIoStoreUsesOnlyUniqueBoundedPairs("complete", true));
        foreach (var (scenario, expectedWarning) in new[]
        {
            ("case", true),
            ("missing", false),
            ("different-directory", false),
            ("duplicate-utoc", false),
            ("duplicate-ucas", false),
            ("short-ucas", false),
            ("oversized-ucas", false),
            ("too-many-entries", false)
        })
        {
            await RunStepAsync(results, $"StagedNestedIoStoreUsesOnlyUniqueBoundedPairs({scenario})",
                () => updates.StagedNestedIoStoreUsesOnlyUniqueBoundedPairs(scenario, expectedWarning));
        }
        await RunStepAsync(results, nameof(ModUpdateApplyTests.CorruptStagedNestedPakRemainsUnknown),
            updates.CorruptStagedNestedPakRemainsUnknown);
    }

    private static async Task RunOperationsRegressionTestsAsync(List<ScenarioResult> results)
    {
        var bags = new BagTests();
        await RunStepAsync(results, nameof(BagTests.MissingOriginalSnapshotDoesNotReportSuccessfulDeactivation),
            bags.MissingOriginalSnapshotDoesNotReportSuccessfulDeactivation);
        await RunStepAsync(results, nameof(BagTests.Preflight_UsesRealSnapshotsForPlannedStatusChanges),
            bags.Preflight_UsesRealSnapshotsForPlannedStatusChanges);
        await RunStepAsync(results, nameof(BagTests.BagActivation_HoldsGameOperationGateAcrossPreflightAndApply),
            bags.BagActivation_HoldsGameOperationGateAcrossPreflightAndApply);
        await RunStepAsync(results, nameof(BagTests.BagSwitch_RestoresOriginalConfigurationAndPersistsState),
            bags.BagSwitch_RestoresOriginalConfigurationAndPersistsState);
        await RunStepAsync(results, nameof(BagTests.BagSwitch_DetectsManualMismatchMissingModsAndRollback),
            bags.BagSwitch_DetectsManualMismatchMissingModsAndRollback);
        await RunStepAsync(results, nameof(BagTests.BagProtection_BlocksChangedArchiveAndVersionBeforeActivation),
            bags.BagProtection_BlocksChangedArchiveAndVersionBeforeActivation);

        var dependencies = new ModDependencyCheckTests();
        await RunStepAsync(results, nameof(ModDependencyCheckTests.Check_ReportsDependencyStatesTransitiveFailuresCyclesAndPersistsResults),
            dependencies.Check_ReportsDependencyStatesTransitiveFailuresCyclesAndPersistsResults);
        await RunStepAsync(results, nameof(ModDependencyCheckTests.Check_DoesNotSaveResultsWhenModChangesAfterGraphRead),
            dependencies.Check_DoesNotSaveResultsWhenModChangesAfterGraphRead);
        await RunStepAsync(results, nameof(ModDependencyCheckTests.Check_DoesNotTurnAnAbsentOptionalRequirementIntoAConflict),
            dependencies.Check_DoesNotTurnAnAbsentOptionalRequirementIntoAConflict);
        await RunStepAsync(results, nameof(ModDependencyCheckTests.EvaluatePlanned_RejectsGraphChangeDuringGraphRead),
            dependencies.EvaluatePlanned_RejectsGraphChangeDuringGraphRead);
        await RunStepAsync(results, nameof(ModDependencyCheckTests.Check_DoesNotReportMissingFromUnknownOrPartialAnalysis),
            dependencies.Check_DoesNotReportMissingFromUnknownOrPartialAnalysis);

        var updates = new ModUpdateTransactionTests();
        await RunStepAsync(results, nameof(ModUpdateTransactionTests.TransactionJournalPersistsPendingAndCompletedStatesAcrossRepositoryInstances),
            updates.TransactionJournalPersistsPendingAndCompletedStatesAcrossRepositoryInstances);

        var repair = new SmartRepairTests();
        await RunStepAsync(results, nameof(SmartRepairTests.UnknownCauseProducesManualActionWithoutRepair),
            repair.UnknownCauseProducesManualActionWithoutRepair);
        await RunStepAsync(results, nameof(SmartRepairTests.ConfirmedMissingModFileRequiresVerifiedWarehouseRecovery),
            repair.ConfirmedMissingModFileRequiresVerifiedWarehouseRecovery);
        await RunStepAsync(results, nameof(SmartRepairTests.RunningGameBlocksRepairAndRecordsHistory),
            repair.RunningGameBlocksRepairAndRecordsHistory);
    }

    private static async Task RunSafetyRegressionTestsAsync(List<ScenarioResult> results)
    {
        var storage = new InfrastructureTests();
        await RunStepAsync(results, nameof(InfrastructureTests.BagDeactivationRestoresDisabledModAndWithdrawsItsDeployedFile),
            storage.BagDeactivationRestoresDisabledModAndWithdrawsItsDeployedFile);
        await RunStepAsync(results, nameof(InfrastructureTests.GameBackup_CopiesOnlyOverwrittenFileVerifiesSha256AndNeverOverwritesIt),
            storage.GameBackup_CopiesOnlyOverwrittenFileVerifiesSha256AndNeverOverwritesIt);
        await RunStepAsync(results, nameof(InfrastructureTests.ModLibrary_BackupFailureRollsBackEarlierFilesFromSameInstall),
            storage.ModLibrary_BackupFailureRollsBackEarlierFilesFromSameInstall);
        await RunStepAsync(results, nameof(InfrastructureTests.RecoverOrphanedDeployment_RestoresVerifiedBackupAndRemovesRegistryEntry),
            storage.RecoverOrphanedDeployment_RestoresVerifiedBackupAndRemovesRegistryEntry);
        await RunStepAsync(results, nameof(InfrastructureTests.RecoverOrphanedDeployment_RemainsCleanAfterStartupRecovery),
            storage.RecoverOrphanedDeployment_RemainsCleanAfterStartupRecovery);
        await RunStepAsync(results, nameof(InfrastructureTests.RecoverOrphanedDeployment_PreservesFileChangedSinceDeployment),
            storage.RecoverOrphanedDeployment_PreservesFileChangedSinceDeployment);
        await RunStepAsync(results, nameof(InfrastructureTests.RecoverOrphanedDeployment_BlocksWhenOriginalBackupIsUnverifiable),
            storage.RecoverOrphanedDeployment_BlocksWhenOriginalBackupIsUnverifiable);
        await RunStepAsync(results, nameof(InfrastructureTests.RecoverOrphanedDeployment_BlocksWhenOriginalBackupIsMissing),
            storage.RecoverOrphanedDeployment_BlocksWhenOriginalBackupIsMissing);
        await RunStepAsync(results, nameof(InfrastructureTests.ModWarehouse_ReusesStableFoldersAndDoesNotDuplicateArchive),
            storage.ModWarehouse_ReusesStableFoldersAndDoesNotDuplicateArchive);
        await RunStepAsync(results, nameof(InfrastructureTests.ModWarehouse_RestoresMissingArchiveFromIndependentDeduplicatedCopyAfterRestart),
            storage.ModWarehouse_RestoresMissingArchiveFromIndependentDeduplicatedCopyAfterRestart);
        foreach (var manifest in new[] { ".relay-archive-manifest.json", ".relay-manifest.json" })
        {
            await RunStepAsync(results, $"ModWarehouse_DeletionPreservesRecoveryCopiesWhenAnotherManifestIsMissing({manifest})",
                () => storage.ModWarehouse_DeletionPreservesRecoveryCopiesWhenAnotherManifestIsMissing(manifest));
        }

        var operations = new SystemIntegrationTests();
        RunStep(results, nameof(SystemIntegrationTests.GameOperations_PreventConcurrentOperationsForSameGame),
            operations.GameOperations_PreventConcurrentOperationsForSameGame);
        await RunStepAsync(results, nameof(SystemIntegrationTests.GameOperations_UserPreemptsVerificationWithoutAllowingConcurrentWriters),
            operations.GameOperations_UserPreemptsVerificationWithoutAllowingConcurrentWriters);
    }

    private static async Task RunShieldFlowRegressionTestsAsync(List<ScenarioResult> results)
    {
        var tests = new InfrastructureTests();
        await RunStepAsync(results, nameof(InfrastructureTests.SafeScan_PersistsResultsAndScansWorkingFiles),
            tests.SafeScan_PersistsResultsAndScansWorkingFiles);
        await RunStepAsync(results, nameof(InfrastructureTests.SafeScan_DoesNotAcceptContentChangedDuringScan),
            tests.SafeScan_DoesNotAcceptContentChangedDuringScan);
        await RunStepAsync(results, nameof(InfrastructureTests.SafeScan_DoesNotScanWhenAnUnchangedDeploymentCannotBeWithdrawn),
            tests.SafeScan_DoesNotScanWhenAnUnchangedDeploymentCannotBeWithdrawn);
        await RunStepAsync(results, nameof(InfrastructureTests.SafeScanRecovery_DoesNotRestoreChangedContent),
            tests.SafeScanRecovery_DoesNotRestoreChangedContent);
        foreach (var state in new[] { "RECOVERY_REQUIRED", "STARTED" })
        {
            await RunStepAsync(results, $"SafeScanRecovery_PreservesFailedWithdrawalForManualInvestigation({state})",
                () => tests.SafeScanRecovery_PreservesFailedWithdrawalForManualInvestigation(state));
        }
        await RunStepAsync(results, nameof(InfrastructureTests.SafeScan_BlocksWhenGameIsRunningBeforeWithdrawingMods),
            tests.SafeScan_BlocksWhenGameIsRunningBeforeWithdrawingMods);
        await RunStepAsync(results, nameof(InfrastructureTests.SafeScan_BlocksWhenGameStateCannotBeVerified),
            tests.SafeScan_BlocksWhenGameStateCannotBeVerified);
        await RunStepAsync(results, nameof(InfrastructureTests.SafeScan_CancellationLeavesRecoverableSessionAndDoesNotRestoreUnscannedMods),
            tests.SafeScan_CancellationLeavesRecoverableSessionAndDoesNotRestoreUnscannedMods);
        await RunStepAsync(results, nameof(InfrastructureTests.SafeScanRecovery_KeepsCorruptedSessionPendingForExplicitRepair),
            tests.SafeScanRecovery_KeepsCorruptedSessionPendingForExplicitRepair);
    }

    private static async Task RunAnalysisRegressionTestsAsync(List<ScenarioResult> results)
    {
        var graph = new ModDependencyGraphTests();
        await RunStepAsync(results, nameof(ModDependencyGraphTests.Graph_TraversesDirectIndirectOptionalAndSharedDependenciesAndFindsCycles),
            graph.Graph_TraversesDirectIndirectOptionalAndSharedDependenciesAndFindsCycles);
        await RunStepAsync(results, nameof(ModDependencyGraphTests.Graph_DoesNotResolveNamesAmbiguousIdsOrTargetsFromOtherGames),
            graph.Graph_DoesNotResolveNamesAmbiguousIdsOrTargetsFromOtherGames);
        await RunStepAsync(results, nameof(ModDependencyGraphTests.Graph_PersistsIdentityAndIncomingDeclarationsAfterTargetRemovalAndRefresh),
            graph.Graph_PersistsIdentityAndIncomingDeclarationsAfterTargetRemovalAndRefresh);
        await RunStepAsync(results, nameof(ModDependencyGraphTests.GraphUpdate_RewritesOnlyTheChangedModDeclarations),
            graph.GraphUpdate_RewritesOnlyTheChangedModDeclarations);

        var order = new ModLoadOrderTests();
        await RunStepAsync(results, nameof(ModLoadOrderTests.EvaluatePlanned_UsesPersistedSnapshotAndRejectsChangedModData),
            order.EvaluatePlanned_UsesPersistedSnapshotAndRejectsChangedModData);
        await RunStepAsync(results, nameof(ModLoadOrderTests.Refresh_OrdersRequiredTransitiveOptionalAndLoadBeforeConstraints),
            order.Refresh_OrdersRequiredTransitiveOptionalAndLoadBeforeConstraints);
        await RunStepAsync(results, nameof(ModLoadOrderTests.Refresh_ReportsDependencyCyclesAndOpposingLoadRules),
            order.Refresh_ReportsDependencyCyclesAndOpposingLoadRules);
        await RunStepAsync(results, nameof(ModLoadOrderTests.Refresh_DoesNotConfirmMissingTargetsFromPartialAnalysis),
            order.Refresh_DoesNotConfirmMissingTargetsFromPartialAnalysis);

        var compatibility = new ModCompatibilityTests();
        await RunStepAsync(results, nameof(ModCompatibilityTests.RefreshAsync_PotentialConflictWarnsAndConfirmedConflictIncompatibility),
            compatibility.RefreshAsync_PotentialConflictWarnsAndConfirmedConflictIncompatibility);
        await RunStepAsync(results, nameof(ModCompatibilityTests.RefreshAsync_CountsOptionalMissingAsVerified),
            compatibility.RefreshAsync_CountsOptionalMissingAsVerified);
        await RunStepAsync(results, nameof(ModCompatibilityTests.RefreshAsync_DoesNotCountUnknownAsVerified),
            compatibility.RefreshAsync_DoesNotCountUnknownAsVerified);
        await RunStepAsync(results, nameof(ModCompatibilityTests.RefreshAsync_NeverRoundsIncompleteLargeLibrariesUpToFullCompatibility),
            compatibility.RefreshAsync_NeverRoundsIncompleteLargeLibrariesUpToFullCompatibility);
        await RunStepAsync(results, nameof(ModCompatibilityTests.EvaluateAsync_DoesNotPersistTheBackgroundResult),
            compatibility.EvaluateAsync_DoesNotPersistTheBackgroundResult);

        var diagnostics = new DiagnosticsTests();
        await RunStepAsync(results, nameof(DiagnosticsTests.GameLogAnalysis_ClassifiesEvidenceAndRedactsSecrets),
            diagnostics.GameLogAnalysis_ClassifiesEvidenceAndRedactsSecrets);
        await RunStepAsync(results, nameof(DiagnosticsTests.GameLogAnalysis_ProcessesOnlyNewAppendedBytesAndDeduplicatesFindings),
            diagnostics.GameLogAnalysis_ProcessesOnlyNewAppendedBytesAndDeduplicatesFindings);
        await RunStepAsync(results, nameof(DiagnosticsTests.GameLogAnalysis_BoundsLargeReadsAndSkipsStaleLogs),
            diagnostics.GameLogAnalysis_BoundsLargeReadsAndSkipsStaleLogs);
        await RunStepAsync(results, nameof(DiagnosticsTests.GameLogAnalysis_CorrelatesOnlyMatchingConfirmedMissingLibraryEvidence),
            diagnostics.GameLogAnalysis_CorrelatesOnlyMatchingConfirmedMissingLibraryEvidence);
        await RunStepAsync(results, nameof(DiagnosticsTests.Diagnostics_StoresAndAcknowledgesEventsAndPerformanceSamples),
            diagnostics.Diagnostics_StoresAndAcknowledgesEventsAndPerformanceSamples);
    }

    private static async Task RunConnectOfflineRegressionTestsAsync(List<ScenarioResult> results)
    {
        var tests = new ConnectTests();
        await RunStepAsync(results, nameof(ConnectTests.ConnectLookup_PersistsApiFailureAndActualRequestCount),
            tests.ConnectLookup_PersistsApiFailureAndActualRequestCount);
        await RunStepAsync(results, nameof(ConnectTests.PlatformAdaptersAreIsolatedAndDoNotMakeNetworkRequests),
            tests.PlatformAdaptersAreIsolatedAndDoNotMakeNetworkRequests);
        await RunStepAsync(results, nameof(ConnectTests.NexusAdapterConfirmsArchiveHashOnlyForExactGameAndFileVersion),
            tests.NexusAdapterConfirmsArchiveHashOnlyForExactGameAndFileVersion);
        await RunStepAsync(results, nameof(ConnectTests.ThunderstoreUsesExactPackageAndCommunityAndReturnsAvailableVersions),
            tests.ThunderstoreUsesExactPackageAndCommunityAndReturnsAvailableVersions);
        await RunStepAsync(results, nameof(ConnectTests.ModIoWithoutCredentialDoesNotSendRequestOrReportSuccess),
            tests.ModIoWithoutCredentialDoesNotSendRequestOrReportSuccess);
        await RunStepAsync(results, nameof(ConnectTests.ModIoRejectsInvalidCredentialWithoutEchoingIt),
            tests.ModIoRejectsInvalidCredentialWithoutEchoingIt);
        await RunStepAsync(results, nameof(ConnectTests.ApiClientHonorsRetryAfterAndRetriesOnlyTransientServerFailures),
            tests.ApiClientHonorsRetryAfterAndRetriesOnlyTransientServerFailures);
        await RunStepAsync(results, nameof(ConnectTests.ApiClientPropagatesCallerCancellation),
            tests.ApiClientPropagatesCallerCancellation);
        await RunStepAsync(results, nameof(ConnectTests.ConnectServiceReturnsStaleCacheExplicitlyWhenPlatformIsOffline),
            tests.ConnectServiceReturnsStaleCacheExplicitlyWhenPlatformIsOffline);
        await RunStepAsync(results, nameof(ConnectTests.ConnectServicePersistsOnlyOneUniqueConfirmedPlatformMatch),
            tests.ConnectServicePersistsOnlyOneUniqueConfirmedPlatformMatch);
        await RunStepAsync(results, nameof(ConnectTests.ConnectServiceDoesNotChooseBetweenConfirmedPlatformMatches),
            tests.ConnectServiceDoesNotChooseBetweenConfirmedPlatformMatches);
        await RunStepAsync(results, nameof(ConnectTests.ConnectServiceSkipsAutomaticLookupForManualSource),
            tests.ConnectServiceSkipsAutomaticLookupForManualSource);
        await RunStepAsync(results, nameof(ConnectTests.ConnectApiClientStreamsDownloadAndVerifiesPlatformChecksum),
            tests.ConnectApiClientStreamsDownloadAndVerifiesPlatformChecksum);
        await RunStepAsync(results, nameof(ConnectTests.CancelledDownloadRemovesPartialFileWithoutCreatingDestination),
            tests.CancelledDownloadRemovesPartialFileWithoutCreatingDestination);
        await RunStepAsync(results, nameof(ConnectTests.DownloadWithIncorrectChecksumLeavesNoArchiveOrPartialFile),
            tests.DownloadWithIncorrectChecksumLeavesNoArchiveOrPartialFile);
        await RunStepAsync(results, nameof(ConnectTests.ConnectApiClientRejectsOffPlatformRedirect),
            tests.ConnectApiClientRejectsOffPlatformRedirect);
    }

    private static async Task RunUpdateSafetyRegressionTestsAsync(List<ScenarioResult> results)
    {
        var tests = new ModUpdateApplyTests();
        foreach (var (engine, modType, resource, source, table, active) in new[]
        {
            ("Godot", "Godot Mod", "shared.tres", "GodotPckOrArchive", "ModGodotResourceIndex", true),
            ("Unreal", "Unreal Mod", "Content/shared.uasset", "UnrealPackageOrArchive", "ModUnrealResourceIndex", false),
            ("Unity", "BepInEx Mod", "shared.assetbundle", "UnityAssetIndex", "ModUnityAssetIndex", true)
        })
        {
            await RunStepAsync(results, $"StagedResourcesWarnWithoutPersistingIndexesOrEdges({engine})",
                () => tests.StagedResourcesWarnWithoutPersistingIndexesOrEdges(engine, modType, resource, source, table, active));
        }
        foreach (var loader in new[] { "BepInEx", "MelonLoader" })
        {
            foreach (var (previousName, previousContent, stagedContent, expected) in new[]
            {
                ("old.cfg", "old", "new", true),
                ("shared.cfg", "other", "new", true),
                ("shared.cfg", "old", "new", false),
                ("old.cfg", "old", "other", false)
            })
            {
                await RunStepAsync(results, $"StagedUnityCheckDistinguishesNewExistingAndSharedFiles({loader},{previousName},{previousContent},{stagedContent})",
                    () => tests.StagedUnityCheckDistinguishesNewExistingAndSharedFiles(loader, previousName, previousContent, stagedContent, expected));
            }
        }
        foreach (var layout in new[] { "mixed-loaders", "duplicate-roots", "unanchored-dll" })
        {
            await RunStepAsync(results, $"StagedUnityCheckReportsAmbiguousLayouts({layout})",
                () => tests.StagedUnityCheckReportsAmbiguousLayouts(layout));
        }
        foreach (var (previous, destination, expected) in new[]
        {
            ("old.cfg", "other-location.cfg", false),
            ("old.cfg", "shared.cfg", true),
            ("shared.cfg", "shared.cfg", true)
        })
        {
            await RunStepAsync(results, $"StagedUnityCheckUsesActualActiveDeploymentPaths({previous},{destination})",
                () => tests.StagedUnityCheckUsesActualActiveDeploymentPaths(previous, destination, expected));
        }
        foreach (var complete in new[] { false, true })
        {
            await RunStepAsync(results, $"StagedUnityCheckRequiresCompleteActiveDeploymentRegistry({complete})",
                () => tests.StagedUnityCheckRequiresCompleteActiveDeploymentRegistry(complete));
        }
        foreach (var state in new[] { "missing", "changed", "unknown-method" })
        {
            await RunStepAsync(results, $"StagedUnityCheckDoesNotConfirmUnverifiedActiveDeployment({state})",
                () => tests.StagedUnityCheckDoesNotConfirmUnverifiedActiveDeployment(state));
        }
        foreach (var modified in new[] { false, true })
        {
            await RunStepAsync(results, $"PreparedArchiveIsPinnedAndMustMatchShieldHash({modified})",
                () => tests.PreparedArchiveIsPinnedAndMustMatchShieldHash(modified));
        }
        foreach (var (state, accepted) in new[]
        {
            ("unchanged", true), ("changed", false), ("missing-hash", false),
            ("pck-empty", true), ("pck-nonempty", false)
        })
        {
            await RunStepAsync(results, $"PreparedWorkMustMatchShieldEvidence({state})",
                () => tests.PreparedWorkMustMatchShieldEvidence(state, accepted));
        }
    }

    private static async Task RunEngineRegressionTestsAsync(List<ScenarioResult> results)
    {
        var tests = new InfrastructureTests();
        await RunStepAsync(results, nameof(InfrastructureTests.EngineDetection_IsolatedScoreMatrixUNUEandGE),
            tests.EngineDetection_IsolatedScoreMatrixUNUEandGE);
        await RunStepAsync(results, nameof(InfrastructureTests.EngineDetection_UnityExeRecognizesRuntimeArchitectureAndVersion),
            tests.EngineDetection_UnityExeRecognizesRuntimeArchitectureAndVersion);
        await RunStepAsync(results, nameof(InfrastructureTests.EngineDetection_ReportsVersionFromHighestScoringUnityExecutable),
            tests.EngineDetection_ReportsVersionFromHighestScoringUnityExecutable);
        await RunStepAsync(results, nameof(InfrastructureTests.EngineDetection_ExeScanAsciiReleaseMarkerReturnsUE),
            tests.EngineDetection_ExeScanAsciiReleaseMarkerReturnsUE);
        await RunStepAsync(results, nameof(InfrastructureTests.EngineDetection_ExeScanUtf16ReleaseMarkerReturnsUE),
            tests.EngineDetection_ExeScanUtf16ReleaseMarkerReturnsUE);
        await RunStepAsync(results, nameof(InfrastructureTests.EngineDetection_GodotExeScanAsciiAndUtf16ReturnsGE),
            tests.EngineDetection_GodotExeScanAsciiAndUtf16ReturnsGE);
        await RunStepAsync(results, nameof(InfrastructureTests.EngineDetection_GodotExeUnverifiedGDPCDoesNotBecomeStrongEvidence),
            tests.EngineDetection_GodotExeUnverifiedGDPCDoesNotBecomeStrongEvidence);
        await RunStepAsync(results, nameof(InfrastructureTests.EngineDetection_GodotPckEmbeddedInExeIsRecognized),
            tests.EngineDetection_GodotPckEmbeddedInExeIsRecognized);
        await RunStepAsync(results, nameof(InfrastructureTests.EngineDetection_AmbiguousUEAndGodotReturnsUnknownWithDeepScan),
            tests.EngineDetection_AmbiguousUEAndGodotReturnsUnknownWithDeepScan);
        await RunStepAsync(results, nameof(InfrastructureTests.EngineDetection_IgnoresModAndBackupFolders),
            tests.EngineDetection_IgnoresModAndBackupFolders);
        var cache = new GameEngineDetectorCacheTests();
        await RunStepAsync(results, nameof(GameEngineDetectorCacheTests.DetectAsync_DoesNotReuseFingerprintWhenRelevantFilesExceedCacheSample),
            cache.DetectAsync_DoesNotReuseFingerprintWhenRelevantFilesExceedCacheSample);
    }

    private static async Task RunIntegrityRegressionTestsAsync(List<ScenarioResult> results)
    {
        var core = new CoreOptimizationTests();
        await RunStepAsync(results, nameof(CoreOptimizationTests.ModRepository_CachesRepeatedGameReadsAndInvalidatesOnUpsert),
            core.ModRepository_CachesRepeatedGameReadsAndInvalidatesOnUpsert);
        await RunStepAsync(results, nameof(CoreOptimizationTests.SQLiteIndexPlanUsesModGameIndex),
            core.SQLiteIndexPlanUsesModGameIndex);
        await RunStepAsync(results, nameof(CoreOptimizationTests.SQLiteConnectionsUseWalBoundedTimeoutAndCache),
            core.SQLiteConnectionsUseWalBoundedTimeoutAndCache);
        await RunStepAsync(results, nameof(CoreOptimizationTests.SQLiteInitializerBacksUpExistingDatabasesBeforeSchemaMigration),
            core.SQLiteInitializerBacksUpExistingDatabasesBeforeSchemaMigration);

        var conflicts = new ModConflictTests(new ScenarioOutput());
        await RunStepAsync(results, nameof(ModConflictTests.ConflictCore_DoesNotTreatMismatchedActiveDeploymentsAsShared),
            conflicts.ConflictCore_DoesNotTreatMismatchedActiveDeploymentsAsShared);
        await RunStepAsync(results, nameof(ModConflictTests.ConflictCore_SharedDeploymentBecomesUnknownAfterExternalChange),
            conflicts.ConflictCore_SharedDeploymentBecomesUnknownAfterExternalChange);
        await RunStepAsync(results, nameof(ModConflictTests.ConflictCore_RehashesExternalDeploymentChanges),
            conflicts.ConflictCore_RehashesExternalDeploymentChanges);
        await RunStepAsync(results, nameof(ModConflictTests.ConflictCheck_PreviewReturnsFreshFindingsWithoutPersistingIndexOrEdges),
            conflicts.ConflictCheck_PreviewReturnsFreshFindingsWithoutPersistingIndexOrEdges);
        await RunStepAsync(results, nameof(ModConflictTests.ConflictCheck_PreviewDoesNotConfirmEdgesWhoseActivityWasProjected),
            conflicts.ConflictCheck_PreviewDoesNotConfirmEdgesWhoseActivityWasProjected);
        foreach (var graphFails in new[] { false, true })
        {
            await RunStepAsync(results, $"ConflictResolution_DoesNotAssumeNoDependentsWhenGraphIsUnavailable({graphFails})",
                () => conflicts.ConflictResolution_DoesNotAssumeNoDependentsWhenGraphIsUnavailable(graphFails));
        }
        await RunStepAsync(results, nameof(ModConflictTests.ConflictResolution_RejectsExternalStatusChangeDespiteRepositoryCache),
            conflicts.ConflictResolution_RejectsExternalStatusChangeDespiteRepositoryCache);
        await RunStepAsync(results, nameof(ModConflictTests.ConflictCore_RejectsArchivePathTraversalAndIndexesLargeFilesConservatively),
            conflicts.ConflictCore_RejectsArchivePathTraversalAndIndexesLargeFilesConservatively);
        foreach (var count in new[] { 0, 10, 100, 1000, 10000 })
        {
            for (var iteration = 1; iteration <= 3; iteration++)
            {
                var name = $"ConflictCore_PerformanceScalesForEmptyAndLargeLibraries({count},iteration={iteration})";
                var output = new ScenarioOutput();
                var measurement = new ModConflictTests(output);
                await RunStepAsync(results, name, async () =>
                {
                    await measurement.ConflictCore_PerformanceScalesForEmptyAndLargeLibraries(count);
                    results.Add(new ScenarioResult(name, "PASS", output.ToString(), null));
                });
            }
        }
    }

    private static async Task RunPresentationRegressionTestsAsync(List<ScenarioResult> results)
    {
        var navigation = new NavigationAndEngineTests();
        RunStep(results, nameof(NavigationAndEngineTests.QuickNavigation_RestoresDropdownStateOneStepAtATime),
            navigation.QuickNavigation_RestoresDropdownStateOneStepAtATime);
        RunStep(results, nameof(NavigationAndEngineTests.QuickNavigation_PreservesFormFieldsAndTruncatesForwardBranch),
            navigation.QuickNavigation_PreservesFormFieldsAndTruncatesForwardBranch);
        await RunStepAsync(results, nameof(NavigationAndEngineTests.ModLibraryShowsDistinctEmptyLibraryAndNoSearchResultsStates),
            navigation.ModLibraryShowsDistinctEmptyLibraryAndNoSearchResultsStates);
        await RunStepAsync(results, nameof(NavigationAndEngineTests.IgnoreNotification_MarksOnlyTheChosenEntryReadWithoutRemovingOrOpeningIt),
            navigation.IgnoreNotification_MarksOnlyTheChosenEntryReadWithoutRemovingOrOpeningIt);
        await RunStepAsync(results, nameof(NavigationAndEngineTests.IgnoreDependencyNotification_PersistsReadStateWithoutResolvingTheProblem),
            navigation.IgnoreDependencyNotification_PersistsReadStateWithoutResolvingTheProblem);
        RunStep(results, nameof(NavigationAndEngineTests.NotificationPresentation_SeparatesUsefulFactsFromDiagnosticsWithoutInventingEvidence),
            navigation.NotificationPresentation_SeparatesUsefulFactsFromDiagnosticsWithoutInventingEvidence);

        var notification = new NotificationPresentationTests();
        RunStep(results, nameof(NotificationPresentationTests.UpdateAvailabilityAndIncompatibilityUseDifferentTitles),
            notification.UpdateAvailabilityAndIncompatibilityUseDifferentTitles);
        RunStep(results, nameof(NotificationPresentationTests.ConfirmedDependencyMatchOffersItsNamePlatformVersionAndOfficialAction),
            notification.ConfirmedDependencyMatchOffersItsNamePlatformVersionAndOfficialAction);
        foreach (var page in new string?[] { null, "https://example.com/Team/Required", "https://thunderstore.io/c/test/p/Other/Required/" })
        {
            RunStep(results, $"ConfirmedDependencyWithoutMatchingOfficialPageDoesNotOfferOpenAction({page ?? "null"})",
                () => notification.ConfirmedDependencyWithoutMatchingOfficialPageDoesNotOfferOpenAction(page));
        }
        RunStep(results, nameof(NotificationPresentationTests.UpdateWithoutPageDoesNotOfferAnUnavailablePageAction),
            notification.UpdateWithoutPageDoesNotOfferAnUnavailablePageAction);
        RunStep(results, nameof(NotificationPresentationTests.UpdateCheckFailureAndWrongGameHaveDistinctProblemTitles),
            notification.UpdateCheckFailureAndWrongGameHaveDistinctProblemTitles);

        var push = new DynamicPushTests();
        RunStep(results, nameof(DynamicPushTests.ReleaseKeepsFaceDownAndDisablingClearsIt),
            push.ReleaseKeepsFaceDownAndDisablingClearsIt);
        RunStep(results, nameof(DynamicPushTests.RepressCancelsReturningState),
            push.RepressCancelsReturningState);
    }

    private static async Task RunRecoveryRegressionTestsAsync(List<ScenarioResult> results)
    {
        var updates = new ModUpdateApplyTests();
        foreach (var state in new[] { "unchanged", "modified", "new-directory", "old-work-modified" })
        {
            await RunStepAsync(results, $"RollbackPreservesChangedNewWorkContent({state})",
                () => updates.RollbackPreservesChangedNewWorkContent(state));
        }
        foreach (var state in new[] { "modified", "unchanged", "missing" })
        {
            await RunStepAsync(results, $"PreviousVersionRestorePreservesUnknownWorkingFiles({state})",
                () => updates.PreviousVersionRestorePreservesUnknownWorkingFiles(state));
        }
        foreach (var missingMod in new[] { false, true })
        {
            await RunStepAsync(results, $"RollbackPreservesWorkingDirectoriesWhenNewDeploymentCannotBeWithdrawn({missingMod})",
                () => updates.RollbackPreservesWorkingDirectoriesWhenNewDeploymentCannotBeWithdrawn(missingMod));
        }
        await RunStepAsync(results, nameof(ModUpdateApplyTests.RollbackReportsFailureWhenSourceCannotBeRestored),
            updates.RollbackReportsFailureWhenSourceCannotBeRestored);
        var storage = new InfrastructureTests();
        await RunStepAsync(results, nameof(InfrastructureTests.ModLibrary_RecoversInterruptedInstallAndPreservesUnknownDestinationContents),
            storage.ModLibrary_RecoversInterruptedInstallAndPreservesUnknownDestinationContents);
        var repair = new SmartRepairTests();
        await RunStepAsync(results, nameof(SmartRepairTests.RepairIgnoresUnrelatedDeploymentIssuesDuringVerification),
            repair.RepairIgnoresUnrelatedDeploymentIssuesDuringVerification);
        var navigation = new NavigationAndEngineTests();
        foreach (var rollbackCompleted in new[] { true, false })
        {
            await RunStepAsync(results, $"StartupRecoveryBlocksFileOperationsUntilRecoveryIsVerified({rollbackCompleted})",
                () => navigation.StartupRecoveryBlocksFileOperationsUntilRecoveryIsVerified(rollbackCompleted));
        }
        await RunStepAsync(results, nameof(NavigationAndEngineTests.StartupSafeScanRecoveryFailureKeepsFileOperationsBlocked),
            navigation.StartupSafeScanRecoveryFailureKeepsFileOperationsBlocked);
    }

    private static async Task RunStorageRegressionTestsAsync(List<ScenarioResult> results)
    {
        var storage = new InfrastructureTests();
        await RunStepAsync(results, nameof(InfrastructureTests.ModLibrary_DisablingSameNamedFilesRestoresTheirOwnGameBackups),
            storage.ModLibrary_DisablingSameNamedFilesRestoresTheirOwnGameBackups);
        await RunStepAsync(results, nameof(InfrastructureTests.DisableAsync_MissingGameDirectoryDoesNotFailRestore),
            storage.DisableAsync_MissingGameDirectoryDoesNotFailRestore);
        await RunStepAsync(results, nameof(InfrastructureTests.ModifiedDeployedFile_IsNotRemovedWithoutUserAcknowledgement),
            storage.ModifiedDeployedFile_IsNotRemovedWithoutUserAcknowledgement);
        await RunStepAsync(results, nameof(InfrastructureTests.ModWarehouse_RemovesOnlyVerifiedSupersededArchive),
            storage.ModWarehouse_RemovesOnlyVerifiedSupersededArchive);
        await RunStepAsync(results, nameof(InfrastructureTests.ModWarehouse_ReportsCorruptArchiveAndNeverOverwritesCorruptRecoveryCopy),
            storage.ModWarehouse_ReportsCorruptArchiveAndNeverOverwritesCorruptRecoveryCopy);
        await RunStepAsync(results, nameof(InfrastructureTests.ModWarehouse_DoesNotBlessArchiveChangedAgainstCurrentIdentityFingerprint),
            storage.ModWarehouse_DoesNotBlessArchiveChangedAgainstCurrentIdentityFingerprint);
        await RunStepAsync(results, nameof(InfrastructureTests.ModWarehouse_MigrationKeepsMetadataAndLeavesOldArchive),
            storage.ModWarehouse_MigrationKeepsMetadataAndLeavesOldArchive);
        await RunStepAsync(results, nameof(InfrastructureTests.ModWarehouse_StagedDeletionCanRestoreOrCommitTheSelectedArchiveOnly),
            storage.ModWarehouse_StagedDeletionCanRestoreOrCommitTheSelectedArchiveOnly);
        await RunStepAsync(results, nameof(InfrastructureTests.BackgroundVerification_DetectsCorruptBackupAndSkipsRunningOrBusyGames),
            storage.BackgroundVerification_DetectsCorruptBackupAndSkipsRunningOrBusyGames);
        var repair = new SmartRepairTests();
        await RunStepAsync(results, nameof(SmartRepairTests.CorruptHistoryPathsAreNotPresentedAsEmpty),
            repair.CorruptHistoryPathsAreNotPresentedAsEmpty);
        await RunStepAsync(results, nameof(SmartRepairTests.UnknownMissingFileIsManualOnly),
            repair.UnknownMissingFileIsManualOnly);
    }

    private static async Task RunCotlStaticTestsAsync(
        List<ScenarioResult> results, string assetRoot, string runId)
    {
        var gameDirectory = Path.Combine(assetRoot, "Game");
        await RunStepAsync(results, "COTL static engine detection", async () =>
        {
            var detection = await new GameEngineDetector().DetectAsync(gameDirectory);
            if (detection.Status != "UN" || detection.UnityRuntime != "Mono")
                throw new InvalidDataException(
                    $"Expected Unity Mono; status={detection.Status}, runtime={detection.UnityRuntime}.");
            results.Add(new ScenarioResult("COTL static engine detection", "PASS",
                $"Engine={detection.EngineName}; runtime={detection.UnityRuntime}; architecture={detection.Architecture}; version={detection.EngineVersion}; score={detection.Score}.", null));
        });

        await RunStepAsync(results, "COTL API archive identity and dependency", async () =>
        {
            var archivePath = Path.Combine(assetRoot, "Mods", "xhayper-COTL_API-0.2.13.zip");
            var work = Path.Combine(GuestRoot, "Runs", runId, "cotl-static-identity");
            Directory.CreateDirectory(work);
            using (var zip = ZipFile.OpenRead(archivePath))
            {
                var manifests = zip.Entries.Where(entry => entry.FullName == "manifest.json").ToArray();
                if (manifests.Length != 1 || manifests[0].Length > 256 * 1024)
                    throw new InvalidDataException("Expected one bounded root manifest.");
                using var input = manifests[0].Open();
                using var output = new FileStream(Path.Combine(work, "manifest.json"), FileMode.CreateNew);
                var buffer = new byte[8192];
                var total = 0;
                int read;
                while ((read = await input.ReadAsync(buffer)) > 0)
                {
                    total += read;
                    if (total > 256 * 1024)
                        throw new InvalidDataException("Manifest exceeds the read limit.");
                    await output.WriteAsync(buffer.AsMemory(0, read));
                }
            }
            var identity = await ModIdentityAnalyzer.AnalyzeAsync(
                new Game { Name = "Cult of the Lamb", InstallPath = gameDirectory, EngineName = "UN" },
                Guid.NewGuid(), archivePath, work);
            if (identity.OriginalId != "xhayper-COTL_API" || identity.Version != "0.2.13" ||
                identity.DependencyAnalysis.Status != ModDependencyAnalysisStatus.Succeeded ||
                !identity.DependencyAnalysis.Declarations.Any(dependency =>
                    dependency.TargetPackageId == "BepInEx-BepInExPack_CultOfTheLamb" &&
                    dependency.TargetVersion == "5.4.21"))
                throw new InvalidDataException("Identity or dependency does not match the archive's manifest.");
            results.Add(new ScenarioResult("COTL API archive identity and dependency", "PASS",
                "Package and dependency match the local archive manifest; plugin DLLs were not analyzed.", null));
        });
    }

    private static async Task RunCotlImportTestsAsync(
        List<ScenarioResult> results, string assetRoot, string runId)
    {
        var dataRoot = Path.Combine(GuestRoot, "Runs", runId, "cotl-import-data");
        var gameDirectory = Path.Combine(assetRoot, "Game");
        var paths = new AppDataPaths(dataRoot);
        var shield = new RelayShieldService(paths);
        var status = await shield.GetStatusAsync();
        if (!status.IsAvailable || !status.IsEnabled || !status.IsRealTimeProtectionEnabled)
        {
            results.Add(new ScenarioResult("COTL Defender availability", "BLOCKED",
                $"Defender unavailable or protection disabled: {status.ErrorMessage}", null));
            return;
        }

        var games = new SqliteGameRepository(paths);
        var mods = new SqliteModRepository(paths);
        var game = new Game
        {
            Name = "Cult of the Lamb",
            InstallPath = gameDirectory,
            ExecutablePath = Path.Combine(gameDirectory, "Cult Of The Lamb.exe"),
            EngineName = "Unity 2022.3.62",
            EngineStatus = "UN"
        };
        await RunStepAsync(results, "COTL create isolated game library", async () =>
        {
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            await games.UpsertAsync(game);
            var stored = await games.GetAllAsync();
            if (stored.Count != 1 || stored[0].Id != game.Id || stored[0].InstallPath != gameDirectory)
                throw new InvalidDataException("Game record was not persisted correctly.");
        });
        if (results[^1].Outcome != "PASS")
            return;

        var library = new ModLibraryService(paths, new ModWarehouseService(paths), shield,
            gameRepository: games, modRepository: mods, engineDetector: new GameEngineDetector());
        var shieldResults = new ModShieldResults(paths);
        foreach (var archiveName in new[]
        {
            "xhayper-COTL_API-0.2.13.zip",
            "KellyBetty-COTL_JSONLoader-0.1.1.zip",
            "p1xel8ted-Trait_Control-0.1.8.zip",
            "Voidptr-NothingNegative-1.0.0.zip"
        })
        {
            var stepName = $"COTL import and SHIELD: {archiveName}";
            await RunStepAsync(results, stepName, async () =>
            {
                var archivePath = Path.Combine(assetRoot, "Mods", archiveName);
                var imported = await library.ImportAsync(game.Id, game.Name, gameDirectory, archivePath);
                if (imported.IsAlreadyInLibrary || imported.ArchiveScan is null ||
                    imported.ExtractedScan is null || imported.Identity is null ||
                    imported.ArchiveScan.Status != "CLEAN" || imported.ExtractedScan.Status != "CLEAN")
                    throw new InvalidDataException("Import did not produce both clean scans and an identity.");
                await using var sourceStream = File.OpenRead(archivePath);
                var sourceHash = Convert.ToHexString(await SHA256.HashDataAsync(sourceStream));
                await using var storedStream = File.OpenRead(imported.ArchivePath);
                var storedHash = Convert.ToHexString(await SHA256.HashDataAsync(storedStream));
                if (!sourceHash.Equals(storedHash, StringComparison.OrdinalIgnoreCase) ||
                    !sourceHash.Equals(imported.ArchiveScan.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Stored archive or scan hash differs from the original.");
                var persisted = (await mods.GetByGameAsync(game.Id)).Single(mod => mod.Id == imported.ModId);
                if (persisted.Status != "NIEZAINSTALOWANY" || persisted.Identity is null ||
                    !string.Equals(persisted.Identity.ArchiveSha256, sourceHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Persisted mod identity or inactive status is incorrect.");
                await shieldResults.RecordAsync(persisted, imported.ArchiveScan, imported.ExtractedScan);
                var summary = await shieldResults.GetSummaryAsync(game.Id, [persisted]);
                if (summary.Clean != 1)
                    throw new InvalidDataException("Current SHIELD summary did not retain the clean scan.");
                results.Add(new ScenarioResult(stepName, "PASS",
                    $"Archive SHA256={sourceHash}; package={imported.Identity.OriginalId ?? "unknown"}; version={imported.Identity.Version ?? "unknown"}; plugins={imported.Identity.Plugins.Count}; dependencyStatus={imported.Identity.DependencyAnalysis.Status}; dependencies={imported.Identity.DependencyAnalysis.Declarations.Count}; Defender={status.AntivirusSignatureVersion ?? "unknown"}.", null));
            });
        }

        await RunStepAsync(results, "COTL import database integrity", async () =>
        {
            await using var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = paths.DatabasePath, Mode = SqliteOpenMode.ReadOnly }.ToString());
            await connection.OpenAsync();
            await using var integrity = connection.CreateCommand();
            integrity.CommandText = "PRAGMA integrity_check;";
            if (!string.Equals(await integrity.ExecuteScalarAsync() as string, "ok", StringComparison.Ordinal))
                throw new InvalidDataException("SQLite integrity_check did not return ok.");
            await using var foreignKeys = connection.CreateCommand();
            foreignKeys.CommandText = "PRAGMA foreign_key_check;";
            await using var reader = await foreignKeys.ExecuteReaderAsync();
            if (await reader.ReadAsync())
                throw new InvalidDataException("SQLite foreign_key_check reported a violation.");
        });
    }

    private static async Task RunCotlCheckTestsAsync(
        List<ScenarioResult> results, string assetRoot, string runId, string importRunId, string? dependencyRoot = null)
    {
        var sourceRoot = Path.Combine(GuestRoot, "Runs", importRunId);
        var sourcePaths = new AppDataPaths(Path.Combine(sourceRoot, "cotl-import-data"));
        var paths = new AppDataPaths(Path.Combine(GuestRoot, "Runs", runId, "cotl-check-data"));
        await RunStepAsync(results, "COTL clone previously verified import database", async () =>
        {
            EnsureNoReparsePoints(sourcePaths.RootDirectory);
            var reportPath = Path.Combine(sourceRoot, "reports", "offline-suite-report.json");
            var report = JsonSerializer.Deserialize<ScenarioReport>(await File.ReadAllTextAsync(reportPath));
            if (report is null || report.Result != "PASS" || report.Batch != "CotlImport" ||
                report.RunId != importRunId || report.Steps.Count != 11 ||
                report.Steps.Any(step => step.Outcome != "PASS") ||
                !report.StagedAssetRoots.TryGetValue("COTL", out var previousAssets) ||
                !string.Equals(previousAssets, assetRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The selected source is not the verified COTL import run.");
            paths.EnsureDirectories();
            await using var source = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = sourcePaths.DatabasePath, Mode = SqliteOpenMode.ReadOnly }.ToString());
            await using var destination = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = paths.DatabasePath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString());
            await source.OpenAsync();
            await destination.OpenAsync();
            source.BackupDatabase(destination);
        });
        if (results[^1].Outcome != "PASS")
            return;

        var games = new SqliteGameRepository(paths);
        var mods = new SqliteModRepository(paths);
        Game? game = null;
        IReadOnlyList<Mod>? libraryMods = null;
        await RunStepAsync(results, "COTL imported library freshness", async () =>
        {
            var gameList = await games.GetAllAsync();
            if (gameList.Count != 1)
                throw new InvalidDataException("The imported game library is not unique.");
            game = gameList[0];
            libraryMods = await mods.GetByGameAsync(game.Id);
            var expectedWarehouse = Path.GetFullPath(sourcePaths.ModsDirectory) + Path.DirectorySeparatorChar;
            if (!string.Equals(game.InstallPath, Path.Combine(assetRoot, "Game"), StringComparison.OrdinalIgnoreCase) ||
                libraryMods.Count != 4 ||
                libraryMods.Any(mod => mod.Status != "NIEZAINSTALOWANY" ||
                    string.IsNullOrWhiteSpace(mod.ArchivePath) ||
                    !Path.GetFullPath(mod.ArchivePath).StartsWith(expectedWarehouse, StringComparison.OrdinalIgnoreCase) ||
                    !ModIdentityAnalyzer.IsCurrent(mod.Identity, mod)))
                throw new InvalidDataException("The saved game, mod paths, status or identity evidence changed.");
        });
        if (results[^1].Outcome != "PASS" || game is null || libraryMods is null)
            return;

        var graph = new ModDependencyGraphService(mods);
        var check = new ModDependencyCheckService(paths, graph);
        if (_auditBatch == "CotlLoader" && dependencyRoot is not null)
        {
            await RunCotlLoaderTestsAsync(results, assetRoot, dependencyRoot, paths, game, mods, libraryMods, graph);
            return;
        }
        if (_auditBatch == "CotlPlan")
        {
            await RunCotlPlanTestsAsync(results, paths, game, mods, libraryMods, graph, check);
            return;
        }
        if (_auditBatch == "CotlUpdate")
        {
            await RunCotlUpdateTestsAsync(results, assetRoot, paths, game, mods, libraryMods, graph);
            return;
        }
        if (dependencyRoot is not null)
        {
            await RunCotlResolveTestsAsync(results, dependencyRoot, paths, game, mods, libraryMods, check);
            return;
        }
        await RunStepAsync(results, "COTL CHECK missing Configuration Manager", async () =>
        {
            var library = new ModLibraryService(paths);
            var deployment = await library.VerifyDeploymentStateAsync(game, libraryMods);
            if (deployment.Issues.Count != 0)
                throw new InvalidDataException("Deployment verification reported issues for the inactive library.");
            var records = await check.CheckAsync(game, libraryMods, deployment);
            var trait = libraryMods.Single(mod => mod.Name.StartsWith("p1xel8ted-Trait_Control", StringComparison.Ordinal));
            var record = records.Single(item => item.SourceModId == trait.Id);
            var matches = record.Results.Where(item =>
                string.Equals(item.TargetIdentifier, "p1xel8ted-BepInEx_Configuration_Manager", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (!matches.Any(item => item.Status == ModDependencyCheckStatus.Missing))
                throw new InvalidDataException($"Missing dependency was not reported: {string.Join("; ", matches.Select(item => $"{item.TargetIdentifier}={item.Status}"))}");
            var saved = await check.GetResultsAsync(game.Id);
            if (saved.Count != libraryMods.Count)
                throw new InvalidDataException("CHECK results were not persisted or are no longer current.");
            results.Add(new ScenarioResult("COTL CHECK missing Configuration Manager", "PASS",
                $"Missing dependency confirmed from Trait Control manifest; records={saved.Count}; all mods inactive.", null));
        });
        await RunStepAsync(results, "COTL SORT inactive library", async () =>
        {
            var service = new ModLoadOrderService(paths, mods, graph, new SqliteModLoadOrderRepository(paths));
            var order = await service.RefreshAsync(game);
            if (order.Status != ModLoadOrderStatus.NotRequired || order.PredictedModIds.Count != 0 || order.WasAppliedToLoader)
                throw new InvalidDataException($"Inactive library produced unexpected SORT status: {order.Status}.");
        });
    }

    private static async Task RunCotlResolveTestsAsync(
        List<ScenarioResult> results, string dependencyRoot, AppDataPaths paths, Game game,
        SqliteModRepository mods, IReadOnlyList<Mod> originalMods, ModDependencyCheckService check)
    {
        var shield = new RelayShieldService(paths);
        var status = await shield.GetStatusAsync();
        if (!status.IsAvailable || !status.IsEnabled || !status.IsRealTimeProtectionEnabled)
        {
            results.Add(new ScenarioResult("COTL dependency Defender availability", "BLOCKED",
                $"Defender unavailable or protection disabled: {status.ErrorMessage}", null));
            return;
        }
        var library = new ModLibraryService(paths, new ModWarehouseService(paths), shield,
            gameRepository: new SqliteGameRepository(paths), modRepository: mods,
            engineDetector: new GameEngineDetector());
        Mod? manager = null;
        await RunStepAsync(results, "COTL import Configuration Manager", async () =>
        {
            var archive = Path.Combine(dependencyRoot, "Fixtures", "p1xel8ted-BepInEx_Configuration_Manager-18.4.1.zip");
            var imported = await library.ImportAsync(game.Id, game.Name, game.InstallPath, archive);
            if (imported.IsAlreadyInLibrary || imported.ArchiveScan is null || imported.ExtractedScan is null ||
                imported.ArchiveScan.Status != "CLEAN" || imported.ExtractedScan.Status != "CLEAN" ||
                imported.Identity?.Name != "BepInEx_Configuration_Manager" ||
                imported.Identity.Version != "18.4.1")
                throw new InvalidDataException("Configuration Manager import or its scanned identity is invalid.");
            manager = (await mods.GetByGameAsync(game.Id)).Single(mod => mod.Id == imported.ModId);
            await new ModShieldResults(paths).RecordAsync(manager, imported.ArchiveScan, imported.ExtractedScan);
            var summary = await new ModShieldResults(paths).GetSummaryAsync(game.Id, [manager]);
            if (manager.Status != "NIEZAINSTALOWANY" || summary.Clean != 1)
                throw new InvalidDataException("Imported manager is not inactive with a current clean scan.");
            results.Add(new ScenarioResult("COTL import Configuration Manager", "PASS",
                $"Package={imported.Identity.OriginalId ?? "unknown"}; version={imported.Identity.Version}; Defender={status.AntivirusSignatureVersion ?? "unknown"}; inactive.", null));
        });
        if (results[^1].Outcome != "PASS" || manager is null)
            return;
        await RunStepAsync(results, "COTL CHECK after adding inactive dependency", async () =>
        {
            var currentMods = await mods.GetByGameAsync(game.Id);
            if (currentMods.Count != originalMods.Count + 1)
                throw new InvalidDataException("Unexpected mod count after dependency import.");
            var deployment = await library.VerifyDeploymentStateAsync(game, currentMods);
            if (deployment.Issues.Count != 0)
                throw new InvalidDataException("Deployment verification reported issues for the inactive library.");
            var records = await check.CheckAsync(game, currentMods, deployment);
            var trait = originalMods.Single(mod => mod.Name.StartsWith("p1xel8ted-Trait_Control", StringComparison.Ordinal));
            var record = records.Single(item => item.SourceModId == trait.Id);
            var matches = record.Results.Where(item =>
                string.Equals(item.TargetIdentifier, "p1xel8ted-BepInEx_Configuration_Manager", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (matches.Length == 0 || matches.Any(item => item.Status == ModDependencyCheckStatus.Satisfied))
                throw new InvalidDataException("The inactive dependency was missing from CHECK or incorrectly treated as active.");
            results.Add(new ScenarioResult("COTL CHECK after adding inactive dependency", "PASS",
                $"Observed statuses: {string.Join(", ", matches.Select(item => item.Status))}; package identity={manager.Identity?.OriginalId ?? "unknown"}. No mod was activated.", null));
        });
    }

    private static async Task RunCotlUpdateTestsAsync(
        List<ScenarioResult> results, string assetRoot, AppDataPaths paths, Game game,
        SqliteModRepository mods, IReadOnlyList<Mod> originalMods, ModDependencyGraphService graph)
    {
        var shield = new RelayShieldService(paths);
        var status = await shield.GetStatusAsync();
        if (!status.IsAvailable || !status.IsEnabled || !status.IsRealTimeProtectionEnabled)
        {
            results.Add(new ScenarioResult("COTL update Defender availability", "BLOCKED",
                $"Defender unavailable or protection disabled: {status.ErrorMessage}", null));
            return;
        }

        await RunStepAsync(results, "COTL prepare newer API version without applying it", async () =>
        {
            var oldMod = originalMods.Single(mod => mod.Identity?.OriginalId == "xhayper-COTL_API");
            if (oldMod.Identity?.Version != "0.2.13" || string.IsNullOrWhiteSpace(oldMod.ArchivePath))
                throw new InvalidDataException("The saved API version is not the expected old package.");
            var oldArchive = oldMod.ArchivePath;
            var beforeGraph = JsonSerializer.Serialize(await graph.GetGraphAsync(game.Id));
            await using var oldStream = File.OpenRead(oldArchive);
            var oldHash = Convert.ToHexString(await SHA256.HashDataAsync(oldStream));
            var archive = Path.Combine(assetRoot, "Mods", "xhayper-COTL_API-0.3.4.zip");
            var library = new ModLibraryService(paths, new ModWarehouseService(paths), shield,
                gameRepository: new SqliteGameRepository(paths), modRepository: mods,
                engineDetector: new GameEngineDetector());
            var prepared = await library.PrepareUpdateArchiveAsync(game, oldMod, archive);
            if (prepared.ModId != oldMod.Id || prepared.Identity?.OriginalId != "xhayper-COTL_API" ||
                prepared.Identity.Version != "0.3.4" || prepared.ArchiveScan?.Status != "CLEAN" ||
                prepared.ExtractedScan?.Status != "CLEAN" || string.IsNullOrWhiteSpace(prepared.StagedWorkDirectory) ||
                !Path.GetFullPath(prepared.StagedWorkDirectory).StartsWith(
                    Path.GetFullPath(paths.ModsDirectory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Prepared update identity, scans or staging directory is invalid.");
            await using var candidateStream = File.OpenRead(archive);
            var candidateHash = Convert.ToHexString(await SHA256.HashDataAsync(candidateStream));
            if (!candidateHash.Equals(prepared.ArchiveScan.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Prepared archive does not match the scanned version.");
            oldStream.Position = 0;
            var oldHashAfter = Convert.ToHexString(await SHA256.HashDataAsync(oldStream));
            var currentMods = await mods.GetByGameAsync(game.Id);
            var current = currentMods.Single(mod => mod.Id == oldMod.Id);
            if (oldHash != oldHashAfter || currentMods.Count != originalMods.Count ||
                current.Identity?.Version != "0.2.13" || current.Status != oldMod.Status ||
                beforeGraph != JsonSerializer.Serialize(await graph.GetGraphAsync(game.Id)))
                throw new InvalidDataException("Preparing the update altered the previous archive, saved mod or dependency graph.");
            results.Add(new ScenarioResult("COTL prepare newer API version without applying it", "PASS",
                $"Old=0.2.13 ({oldHash}); staged=0.3.4 ({candidateHash}); same Mod.Id; Defender={status.AntivirusSignatureVersion ?? "unknown"}; not applied.", null));
        });
    }

    private static async Task RunCotlPlanTestsAsync(
        List<ScenarioResult> results, AppDataPaths paths, Game game, SqliteModRepository mods,
        IReadOnlyList<Mod> originalMods, ModDependencyGraphService graph, ModDependencyCheckService check)
    {
        await RunStepAsync(results, "COTL planned CHECK and SORT do not change library", async () =>
        {
            var api = originalMods.Single(mod => mod.Identity?.OriginalId == "xhayper-COTL_API");
            var jsonLoader = originalMods.Single(mod => mod.Identity?.Name == "COTL_JSONLoader");
            var beforeGraph = JsonSerializer.Serialize(await graph.GetGraphAsync(game.Id));
            var sortRepository = new SqliteModLoadOrderRepository(paths);
            var beforeSort = await sortRepository.GetAsync(game.Id);
            var planned = originalMods.Select(mod => mod.Id == api.Id || mod.Id == jsonLoader.Id
                ? mod with { Status = "AKTYWNY" } : mod).ToArray();
            var checkRecords = await check.EvaluatePlannedAsync(game, originalMods, planned);
            var loaderCheck = checkRecords.Single(record => record.SourceModId == jsonLoader.Id);
            var apiDependencies = loaderCheck.Results.Where(result =>
                string.Equals(result.TargetIdentifier, "xhayper-COTL_API", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (apiDependencies.Length == 0 ||
                apiDependencies.Any(result => result.Status != ModDependencyCheckStatus.Unknown))
                throw new InvalidDataException("Planned CHECK did not preserve the API dependency's uncertain version semantics.");
            var sorter = new ModLoadOrderService(paths, mods, graph, sortRepository);
            var predicted = await sorter.EvaluatePlannedAsync(game, planned);
            var savedMods = await mods.GetByGameAsync(game.Id);
            if (savedMods.Count != originalMods.Count ||
                savedMods.Any(mod => mod.Status != "NIEZAINSTALOWANY") ||
                beforeGraph != JsonSerializer.Serialize(await graph.GetGraphAsync(game.Id)) ||
                JsonSerializer.Serialize(beforeSort) != JsonSerializer.Serialize(await sortRepository.GetAsync(game.Id)) ||
                predicted.WasAppliedToLoader)
                throw new InvalidDataException("Planned evaluation altered saved state or loader configuration.");
            results.Add(new ScenarioResult("COTL planned CHECK and SORT do not change library", "PASS",
                $"Hypothetical API requirement={string.Join(", ", apiDependencies.Select(result => result.Status))}; SORT={predicted.Status}; issues={string.Join(" | ", predicted.Issues.Select(issue => $"{issue.Kind}: {issue.Reason}"))}; no mods were activated.", null));
        });
    }

    private static async Task RunCotlLoaderTestsAsync(
        List<ScenarioResult> results, string assetRoot, string dependencyRoot, AppDataPaths paths, Game game,
        SqliteModRepository mods, IReadOnlyList<Mod> originalMods, ModDependencyGraphService graph)
    {
        var shield = new RelayShieldService(paths);
        var status = await shield.GetStatusAsync();
        if (!status.IsAvailable || !status.IsEnabled || !status.IsRealTimeProtectionEnabled)
        {
            results.Add(new ScenarioResult("COTL loader Defender availability", "BLOCKED",
                $"Defender unavailable or protection disabled: {status.ErrorMessage}", null));
            return;
        }
        await RunStepAsync(results, "COTL import verified official BepInEx package", async () =>
        {
            var archive = Path.Combine(dependencyRoot, "Fixtures", "BepInEx_win_x64_5.4.23.5.zip");
            const string officialSha256 = "82F9878551030F54657792C0740D9D51A09500EEAE1FBA21106B0C441E6732C4";
            if (new FileInfo(archive).Length != 639118)
                throw new InvalidDataException("Official loader archive size does not match release metadata.");
            await using var stream = File.OpenRead(archive);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream));
            if (hash != officialSha256)
                throw new InvalidDataException("Official loader archive hash does not match release metadata.");
            var beforeGraph = JsonSerializer.Serialize(await graph.GetGraphAsync(game.Id));
            var loaderId = Guid.NewGuid();
            var library = new ModLibraryService(paths, new ModWarehouseService(paths), shield,
                gameRepository: new SqliteGameRepository(paths), modRepository: mods,
                engineDetector: new GameEngineDetector());
            var imported = await library.ImportLoaderPackageAsync(
                game.Id, game.Name, game.InstallPath, archive, loaderId);
            if (imported.ModId != loaderId || imported.ArchiveScan?.Status != "CLEAN" ||
                imported.ExtractedScan?.Status != "CLEAN" ||
                !string.Equals(imported.ArchiveScan.Sha256, officialSha256, StringComparison.OrdinalIgnoreCase) ||
                imported.Identity?.RelayModId != loaderId ||
                !Path.GetFullPath(imported.ArchivePath).StartsWith(
                    Path.GetFullPath(paths.ModsDirectory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Official loader package import, scan or staging identity failed.");
            var currentMods = await mods.GetByGameAsync(game.Id);
            if (currentMods.Count != originalMods.Count ||
                currentMods.Any(mod => mod.Status != "NIEZAINSTALOWANY") ||
                beforeGraph != JsonSerializer.Serialize(await graph.GetGraphAsync(game.Id)))
                throw new InvalidDataException("Loader preparation unexpectedly changed the saved library or graph.");
            results.Add(new ScenarioResult("COTL import verified official BepInEx package", "PASS",
                $"Official SHA256={hash}; Defender={status.AntivirusSignatureVersion ?? "unknown"}; not installed or executed.", null));
        });
        await RunStepAsync(results, "COTL game assets unchanged after loader preparation",
            () => ValidateAssetSetAsync("COTL", assetRoot));
    }

    private static List<string> ValidateZipWithoutExtraction(string path, long maximumBytes)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length > maximumBytes)
            throw new InvalidDataException($"ZIP fixture is missing or exceeds its bounded size: '{Path.GetFileName(path)}'.");

        using var archive = ZipFile.OpenRead(path);
        if (archive.Entries.Count is 0 or > MaximumArchiveEntries)
            throw new InvalidDataException("ZIP fixture has an unsupported entry count.");

        var names = new List<string>(archive.Entries.Count);
        foreach (var entry in archive.Entries)
        {
            var normalized = entry.FullName.Replace('\\', '/');
            if (normalized.StartsWith("/", StringComparison.Ordinal) ||
                normalized.Split('/').Any(part => part is "." or "..") ||
                normalized.Contains(':') ||
                entry.Length > maximumBytes)
            {
                throw new InvalidDataException($"Unsafe or oversized ZIP entry: '{entry.FullName}'.");
            }
            names.Add(normalized);
        }

        return names;
    }

    private static byte[] ReadZipEntry(string archivePath, string name)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        var entry = archive.GetEntry(name)
            ?? throw new InvalidDataException($"ZIP entry '{name}' is missing.");
        if (entry.Length > 2_000)
            throw new InvalidDataException($"ZIP entry '{name}' exceeds the fixture read limit.");
        using var stream = entry.Open();
        using var buffer = new MemoryStream(Math.Min((int)entry.Length, 2_000));
        var chunk = new byte[512];
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (buffer.Length + read > 2_000)
                throw new InvalidDataException($"ZIP entry '{name}' exceeded the actual fixture read limit.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static void EnsureInvalidZip(string path)
    {
        try
        {
            using var archive = ZipFile.OpenRead(path);
        }
        catch (InvalidDataException)
        {
            return;
        }
        throw new InvalidDataException($"Malformed archive fixture unexpectedly parsed: '{Path.GetFileName(path)}'.");
    }

    private static void EnsureNoReparsePoints(string path)
    {
        var current = new DirectoryInfo(Path.GetFullPath(path));
        while (current is not null && current.FullName.StartsWith(GuestRoot, StringComparison.OrdinalIgnoreCase))
        {
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Staged path contains a reparse point: '{current.FullName}'.");
            current = current.Parent;
        }

        foreach (var child in Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories))
        {
            if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Staged asset tree contains a reparse point: '{child}'.");
        }
    }

    private static void RunStep(List<ScenarioResult> results, string name, Action action)
    {
        if (CancellationRequested())
            return;
        try
        {
            action();
            results.Add(new ScenarioResult(name, "PASS", null, null));
            WriteStatus(CancellationRequested() ? "CANCEL_REQUESTED" : "RUNNING", name, results);
        }
        catch (Exception exception)
        {
            results.Add(new ScenarioResult(name, "FAIL", exception.Message, exception.ToString()));
        }
    }

    private static async Task RunStepAsync(List<ScenarioResult> results, string name, Func<Task> action)
    {
        if (CancellationRequested())
            return;
        try
        {
            await action();
            if (!results.Any(result => result.Name == name))
                results.Add(new ScenarioResult(name, "PASS", null, null));
            WriteStatus(CancellationRequested() ? "CANCEL_REQUESTED" : "RUNNING", name, results);
        }
        catch (Exception exception)
        {
            results.Add(new ScenarioResult(name, "FAIL", exception.Message, exception.ToString()));
        }
    }

    private sealed record AssetManifest(
        int FormatVersion,
        string TestAssetSet,
        int FileCount,
        IReadOnlyList<AssetManifestEntry> Files);

    private sealed record AssetManifestEntry(string Path, long Length, string SHA256);

    private sealed record ScenarioResult(string Name, string Outcome, string? Message, string? Details);

    private sealed class ScenarioOutput : ITestOutputHelper
    {
        private readonly StringBuilder _output = new();
        public void WriteLine(string message) => _output.AppendLine(message);
        public void WriteLine(string format, params object[] args) =>
            _output.AppendLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, format, args));
        public override string ToString() => _output.ToString().TrimEnd();
    }

    private sealed record AuditBatch(string Batch, string? CotlAssetRunId, string? CotlImportRunId);

    private sealed record ScenarioReport(
        string Result,
        string Suite,
        string RunId,
        string? Batch,
        IReadOnlyDictionary<string, string> StagedAssetRoots,
        IReadOnlyList<ScenarioResult> Steps,
        DateTimeOffset CompletedUtc);

    private sealed record ScenarioStatus(
        string Result,
        string RunId,
        int ProcessId,
        string CurrentStep,
        int CompletedSteps,
        DateTimeOffset UpdatedUtc);
}
