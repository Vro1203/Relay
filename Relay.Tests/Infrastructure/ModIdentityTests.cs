using System.Security.Cryptography;
using System.Text;
using System.IO.Compression;
using Microsoft.Data.Sqlite;
using Relay.Core.Models;
using Relay.Infrastructure.Database;
using Relay.Infrastructure.Storage;
using Xunit;

[assembly: MelonLoader.MelonInfo(typeof(Relay.Tests.Infrastructure.IdentityFixturePlugin), "Fixture Plugin", "1.2.3", "Fixture Author", "")]
[assembly: MelonLoader.MelonID("fixture.melon.guid")]
[assembly: MelonLoader.MelonAdditionalDependencies("Relay.Core", "ThirdParty.Bundled", "ThirdParty.External")]
[assembly: MelonLoader.MelonOptionalDependencies("Optional.Library")]
[assembly: MelonLoader.MelonIncompatibleAssemblies("Conflicting.Library")]
[assembly: MelonLoader.MelonPriority(25)]
[assembly: MelonLoader.MelonGame("Fixture Studio", "Fixture Game")]
[assembly: MelonLoader.MelonGameVersion("1.2.3")]
[assembly: MelonLoader.MelonPlatformDomain(MelonLoader.MelonPlatformDomainAttribute.CompatibleDomains.IL2CPP)]
[assembly: MelonLoader.MelonPlatform(
    MelonLoader.MelonPlatformAttribute.CompatiblePlatforms.WINDOWS_X64,
    MelonLoader.MelonPlatformAttribute.CompatiblePlatforms.LINUX)]
[assembly: MelonLoader.VerifyLoaderVersion(1, 2, 3, true)]
[assembly: MelonLoader.VerifyLoaderVersion(1, 2, 3, 4)]
[assembly: MelonLoader.VerifyLoaderBuild("fixture-build-hash")]

namespace Relay.Tests.Infrastructure
{
public sealed class ModIdentityTests
{
    [Fact]
    public async Task Analyzer_RecognizesGodotAndThunderstoreManifestMetadata()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var godotRoot = Path.Combine(root, "godot");
            Directory.CreateDirectory(godotRoot);
            await File.WriteAllTextAsync(
                Path.Combine(godotRoot, "manifest.json"),
                """{"namespace":"ExampleTeam","name":"ExampleMod","version_number":"2.4.0","author":"Example Author","supported_games":["Example Game"]}""");
            var godotArchive = Path.Combine(root, "godot.zip");
            await File.WriteAllTextAsync(godotArchive, "godot archive");

            var godot = await ModIdentityAnalyzer.AnalyzeAsync(
                new Game { Name = "Godot Game", InstallPath = root, EngineName = "Godot" },
                Guid.NewGuid(),
                godotArchive,
                godotRoot);

            Assert.Equal("ExampleTeam-ExampleMod", godot.OriginalId);
            Assert.Equal("ExampleMod", godot.Name);
            Assert.Equal("Example Author", godot.Author);
            Assert.Equal("2.4.0", godot.Version);
            Assert.Equal("GE", godot.Engine);
            Assert.Equal(ModIdentityConfidence.Confirmed, godot.Confidence);
            Assert.Equal("Example Game", Assert.Single(godot.SupportedGames));
            Assert.NotEqual(godot.ContentSha256, godot.ArchiveSha256);

            var thunderstoreRoot = Path.Combine(root, "thunderstore");
            Directory.CreateDirectory(thunderstoreRoot);
            await File.WriteAllTextAsync(
                Path.Combine(thunderstoreRoot, "manifest.json"),
                """{"name":"ExampleTeam-ExampleMod","version_number":"3.1.0","website_url":"https://thunderstore.io/c/example/p/ExampleTeam/ExampleMod/","loader":"BepInEx","runtime":"IL2CPP","supportedGames":["Example Game"]}""");
            var thunderstore = await ModIdentityAnalyzer.AnalyzeAsync(
                new Game { Name = "Unknown Game", InstallPath = root },
                Guid.NewGuid(),
                godotArchive,
                thunderstoreRoot);

            Assert.Equal("ExampleTeam-ExampleMod", thunderstore.OriginalId);
            Assert.Equal("ExampleMod", thunderstore.Name);
            Assert.Equal("ExampleTeam", thunderstore.Author);
            Assert.Equal("3.1.0", thunderstore.Version);
            Assert.Equal("https://thunderstore.io/c/example/p/ExampleTeam/ExampleMod/", thunderstore.SourceOrigin);
            Assert.Equal("BepInEx", thunderstore.RequiredModLoader);
            Assert.Equal("IL2CPP", thunderstore.Runtime);
            Assert.Equal("UN", thunderstore.Engine);
            Assert.Equal("Example Game", Assert.Single(thunderstore.SupportedGames));
            Assert.Equal(ModIdentityConfidence.Confirmed, thunderstore.Confidence);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AnalyzerReadsGodotDependencyKindsAndFlagsDuplicateSelfAndConflictingDeclarations()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var extracted = Path.Combine(root, "warehouse");
            var modDirectory = Path.Combine(extracted, "mods-unpacked", "Team-Current");
            Directory.CreateDirectory(modDirectory);
            await File.WriteAllTextAsync(
                Path.Combine(modDirectory, "manifest.json"),
                """
                {
                  "namespace": "Team",
                  "name": "Current",
                  "version_number": "1.0.0",
                  "dependencies": ["Team-Base", "Team-Base", "Team-Current", "Team-Versioned-1.2.0"],
                  "extra": {
                    "godot": {
                      "optional_dependencies": ["Team-Base", "Team-Optional"],
                      "load_before": ["Team-Later"],
                      "incompatibilities": ["Team-Bad"],
                      "compatible_game_version": "1.2.*",
                      "compatible_mod_loader_version": ">=6.0"
                    }
                  }
                }
                """);
            var archive = CreateZipArchive(Path.Combine(root, "godot.zip"));
            var identity = await ModIdentityAnalyzer.AnalyzeAsync(
                new Game { Name = "Godot Game", InstallPath = root, EngineName = "Godot" },
                Guid.NewGuid(),
                archive,
                extracted);

            var analysis = identity.DependencyAnalysis;
            Assert.Equal(ModDependencyAnalysisStatus.Ambiguous, analysis.Status);
            Assert.Equal(1, analysis.ManifestCount);
            Assert.All(analysis.Declarations, declaration =>
                Assert.Equal("Team-Current", declaration.DeclaringModId));
            Assert.Equal(4, analysis.Declarations.Count(item => item.Kind == ModDependencyKind.Required));
            Assert.Equal(2, analysis.Declarations.Count(item =>
                item.Kind == ModDependencyKind.Required && item.IsDuplicate));
            Assert.Contains(analysis.Declarations, item =>
                item.Kind == ModDependencyKind.Required
                && item.TargetModId == "Team-Current"
                && item.IsSelfReference);
            Assert.Contains(analysis.Declarations, item =>
                item.Kind == ModDependencyKind.Required
                && item.TargetModId == "Team-Versioned-1.2.0"
                && item.TargetPackageId is null);
            Assert.Contains(analysis.Declarations, item =>
                item.Kind == ModDependencyKind.Optional && item.TargetModId == "Team-Optional");
            Assert.Contains(analysis.Declarations, item =>
                item.Kind == ModDependencyKind.LoadBefore && item.TargetModId == "Team-Later");
            Assert.Contains(analysis.Declarations, item =>
                item.Kind == ModDependencyKind.Incompatible && item.TargetModId == "Team-Bad");
            Assert.Contains(analysis.Declarations, item =>
                item.Kind == ModDependencyKind.GameVersion
                && item.VersionRequirement == "1.2.*");
            Assert.Contains(analysis.Declarations, item =>
                item.Kind == ModDependencyKind.LoaderVersion
                && item.VersionRequirement == ">=6.0");
            Assert.Contains(analysis.Diagnostics, diagnostic => diagnostic.Contains("Sprzeczne typy"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AnalyzerSeparatesThunderstorePackageDependenciesAndTracksAnalysisState()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var extracted = Path.Combine(root, "extracted");
            Directory.CreateDirectory(extracted);
            var manifestPath = Path.Combine(extracted, "manifest.json");
            await File.WriteAllTextAsync(
                manifestPath,
                """{"name":"Team-Current","version_number":"1.0.0","dependencies":["Team-Base-2.1.0"]}""");
            var archive = CreateZipArchive(Path.Combine(root, "package.zip"));
            var game = new Game { Name = "Godot Game", InstallPath = root, EngineName = "Godot" };
            var modId = Guid.NewGuid();

            var identity = await ModIdentityAnalyzer.AnalyzeAsync(game, modId, archive, extracted);
            var packageDependency = Assert.Single(identity.DependencyAnalysis.Declarations);
            Assert.Equal(ModDependencyAnalysisStatus.Succeeded, identity.DependencyAnalysis.Status);
            Assert.Null(packageDependency.DeclaringModId);
            Assert.Equal("Team-Current", packageDependency.DeclaringPackageId);
            Assert.Null(packageDependency.TargetModId);
            Assert.Equal("Team-Base", packageDependency.TargetPackageId);
            Assert.Equal("2.1.0", packageDependency.TargetVersion);
            Assert.Equal(ModIdentityConfidence.Confirmed, packageDependency.Confidence);

            var mod = new Mod
            {
                Id = modId,
                GameId = game.Id,
                Name = "Thunderstore package",
                ArchivePath = archive,
                Identity = identity
            };
            await File.WriteAllTextAsync(
                manifestPath,
                """{"namespace":"Team","name":"Current","dependencies":[]}""");
            Assert.False(ModIdentityAnalyzer.IsCurrent(identity, mod));

            var emptyIdentity = await ModIdentityAnalyzer.AnalyzeAsync(game, modId, archive, extracted);
            Assert.Equal(ModDependencyAnalysisStatus.NoDependencies, emptyIdentity.DependencyAnalysis.Status);
            Assert.Empty(emptyIdentity.DependencyAnalysis.Declarations);

            await File.WriteAllTextAsync(manifestPath, "{invalid");
            var malformedIdentity = await ModIdentityAnalyzer.AnalyzeAsync(game, modId, archive, extracted);
            Assert.Equal(ModDependencyAnalysisStatus.AnalysisFailed, malformedIdentity.DependencyAnalysis.Status);
            Assert.NotEmpty(malformedIdentity.DependencyAnalysis.Diagnostics);

            File.Delete(manifestPath);
            var missingIdentity = await ModIdentityAnalyzer.AnalyzeAsync(game, modId, archive, extracted);
            Assert.Equal(ModDependencyAnalysisStatus.ManifestNotFound, missingIdentity.DependencyAnalysis.Status);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AnalyzerRefreshesLegacyUnanalyzedUnrealIdentityAsUnknown()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var workDirectory = Path.Combine(root, "_work");
            Directory.CreateDirectory(workDirectory);
            var archive = CreateZipArchive(Path.Combine(root, "unreal.zip"));
            var game = new Game { Name = "Unreal fixture", InstallPath = root, EngineName = "Unreal Engine" };
            var modId = Guid.NewGuid();
            var identity = await ModIdentityAnalyzer.AnalyzeAsync(game, modId, archive, workDirectory);
            var mod = new Mod
            {
                Id = modId,
                GameId = game.Id,
                Name = "Unreal fixture mod",
                ArchivePath = archive,
                Identity = identity
            };

            Assert.Equal(ModDependencyAnalysisStatus.Unknown, identity.DependencyAnalysis.Status);
            Assert.True(ModIdentityAnalyzer.IsCurrent(identity, mod));

            var legacyIdentity = identity with
            {
                DependencyAnalysis = new ModDependencyAnalysis
                {
                    Status = ModDependencyAnalysisStatus.NotAnalyzed
                }
            };
            Assert.False(ModIdentityAnalyzer.IsCurrent(legacyIdentity, mod with { Identity = legacyIdentity }));

            var refreshed = await ModIdentityAnalyzer.AnalyzeAsync(game, modId, archive, workDirectory);
            Assert.Equal(ModDependencyAnalysisStatus.Unknown, refreshed.DependencyAnalysis.Status);
            Assert.Empty(refreshed.DependencyAnalysis.Declarations);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AnalyzerReadsMultipleGodotManifestsDirectlyFromArchive()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var extracted = Path.Combine(root, "extracted");
            Directory.CreateDirectory(extracted);
            var archive = CreateZipArchive(
                Path.Combine(root, "mods.zip"),
                ("mods-unpacked/Team-One/manifest.json",
                    """{"namespace":"Team","name":"One","dependencies":["Team-Base"]}"""),
                ("mods-unpacked/Team-Two/manifest.json",
                    """{"namespace":"Team","name":"Two","dependencies":["Team-Other"],"extra":{"godot":{"optionalDependencies":["Team-Optional"],"loadBefore":["Team-Later"],"compatibleGameVersion":"4.0"}}}"""));

            var identity = await ModIdentityAnalyzer.AnalyzeAsync(
                new Game { Name = "Godot Game", InstallPath = root, EngineName = "GE" },
                Guid.NewGuid(),
                archive,
                extracted);

            Assert.Equal(ModDependencyAnalysisStatus.Succeeded, identity.DependencyAnalysis.Status);
            Assert.Equal(2, identity.DependencyAnalysis.ManifestCount);
            Assert.Contains(identity.DependencyAnalysis.Declarations, item =>
                item.DeclaringModId == "Team-One" && item.TargetModId == "Team-Base");
            Assert.Contains(identity.DependencyAnalysis.Declarations, item =>
                item.DeclaringModId == "Team-Two" && item.TargetModId == "Team-Other");
            Assert.Contains(identity.DependencyAnalysis.Declarations, item =>
                item.DeclaringModId == "Team-Two"
                && item.Kind == ModDependencyKind.Optional
                && item.TargetModId == "Team-Optional");
            Assert.Contains(identity.DependencyAnalysis.Declarations, item =>
                item.DeclaringModId == "Team-Two"
                && item.Kind == ModDependencyKind.LoadBefore
                && item.TargetModId == "Team-Later");
            Assert.Contains(identity.DependencyAnalysis.Declarations, item =>
                item.DeclaringModId == "Team-Two"
                && item.Kind == ModDependencyKind.GameVersion
                && item.VersionRequirement == "4.0");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Analyzer_KeepsMultipleUnrealPluginsSeparateFromPackageIdentity()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var extracted = Path.Combine(root, "extracted");
            Directory.CreateDirectory(extracted);
            await File.WriteAllTextAsync(
                Path.Combine(extracted, "FirstPlugin.uplugin"),
                """{"FriendlyName":"Shared Name","Version":1,"VersionName":"1.0","CreatedBy":"Author One"}""");
            await File.WriteAllTextAsync(
                Path.Combine(extracted, "SecondPlugin.uplugin"),
                """{"FriendlyName":"Shared Name","Version":2,"VersionName":"2.0","CreatedBy":"Author Two"}""");
            var archive = Path.Combine(root, "plugins.zip");
            await File.WriteAllTextAsync(archive, "archive");

            var identity = await ModIdentityAnalyzer.AnalyzeAsync(
                new Game { Name = "Unreal Game", InstallPath = root, EngineName = "Unreal Engine" },
                Guid.NewGuid(),
                archive,
                extracted);

            Assert.Null(identity.OriginalId);
            Assert.Equal("UE", identity.Engine);
            Assert.Equal(2, identity.Plugins.Count);
            Assert.Contains(identity.Plugins, plugin =>
                plugin.OriginalId == "FirstPlugin"
                && plugin.Name == "Shared Name"
                && plugin.Version == "1.0");
            Assert.Contains(identity.Plugins, plugin =>
                plugin.OriginalId == "SecondPlugin"
                && plugin.Name == "Shared Name"
                && plugin.Version == "2.0");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AnalyzerReadsUnityAttributesFromDllWithoutLoadingIt()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var extracted = Path.Combine(root, "extracted");
            Directory.CreateDirectory(extracted);
            File.Copy(
                typeof(ModIdentityTests).Assembly.Location,
                Path.Combine(extracted, "fixture.dll"));
            var archive = Path.Combine(root, "unity.zip");
            await File.WriteAllTextAsync(archive, "archive");

            var identity = await ModIdentityAnalyzer.AnalyzeAsync(
                new Game { Name = "Unity Game", InstallPath = root, EngineName = "Unity" },
                Guid.NewGuid(),
                archive,
                extracted);

            var melonPlugin = Assert.Single(identity.Plugins, item => item.OriginalId == "fixture.melon.guid");
            Assert.Equal("Fixture Plugin", melonPlugin.Name);
            Assert.Equal("Fixture Author", melonPlugin.Author);
            Assert.Equal("1.2.3", melonPlugin.Version);
            Assert.Equal(typeof(ModIdentityTests).Assembly.GetName().Name, melonPlugin.AssemblyName);
            var bepinexPlugin = Assert.Single(identity.Plugins, item => item.OriginalId == "fixture.bepinex.guid");
            Assert.Equal("Fixture Plugin", bepinexPlugin.Name);
            Assert.Equal("UN", identity.Engine);
            Assert.Null(identity.RequiredModLoader);
            Assert.Equal(ModIdentityConfidence.Confirmed, melonPlugin.Confidence);
            Assert.NotEmpty(melonPlugin.AssemblyReferences);
            Assert.Contains("różne wymagane Mod Loadery", identity.MetadataWarning);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AnalyzerReadsBepInExAndMelonLoaderDependencyAttributesStatically()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var extracted = Path.Combine(root, "extracted");
            Directory.CreateDirectory(extracted);
            File.Copy(typeof(ModIdentityTests).Assembly.Location, Path.Combine(extracted, "fixture.dll"));
            File.Copy(typeof(Mod).Assembly.Location, Path.Combine(extracted, "Relay.Core.dll"));
            var archive = CreateZipArchiveWithFile(
                Path.Combine(root, "unity.zip"),
                "Plugins/fixture.dll",
                typeof(ModIdentityTests).Assembly.Location);

            var identity = await ModIdentityAnalyzer.AnalyzeAsync(
                new Game { Name = "Unity Game", InstallPath = root, EngineName = "Unity" },
                Guid.NewGuid(),
                archive,
                extracted);
            var declarations = identity.DependencyAnalysis.Declarations;

            Assert.Equal(ModDependencyAnalysisStatus.Ambiguous, identity.DependencyAnalysis.Status);
            Assert.True(identity.DependencyAnalysis.AssemblyCount > 0);
            Assert.Contains(declarations, item =>
                item.Kind == ModDependencyKind.Required
                && item.TargetKind == ModDependencyTargetKind.Mod
                && item.TargetModId == "fixture.required"
                && item.TargetMustLoadBefore
                && item.Confidence == ModIdentityConfidence.Confirmed);
            Assert.Contains(declarations, item =>
                item.Kind == ModDependencyKind.Optional
                && item.TargetModId == "fixture.optional"
                && item.TargetMustLoadBefore);
            Assert.Contains(declarations, item =>
                item.Kind == ModDependencyKind.Required
                && item.TargetModId == "fixture.minimum"
                && item.VersionRequirement == "1.2.3");
            Assert.Contains(declarations, item =>
                item.Kind == ModDependencyKind.Required
                && item.TargetModId == "fixture.bepinex.guid"
                && item.IsSelfReference);
            Assert.Contains(declarations, item =>
                item.Kind == ModDependencyKind.Incompatible
                && item.TargetModId == "fixture.incompatible");
            Assert.Contains(declarations, item =>
                item.Kind == ModDependencyKind.GameProcess
                && item.TargetValue == "FixtureGame.exe");
            Assert.Contains(declarations, item =>
                item.Kind == ModDependencyKind.Required
                && item.TargetKind == ModDependencyTargetKind.Assembly
                && item.TargetName == "Relay.Core"
                && item.IsBundledInPackage);
            Assert.Contains(declarations, item =>
                item.Kind == ModDependencyKind.Optional
                && item.TargetKind == ModDependencyTargetKind.Assembly
                && item.TargetName == "Optional.Library");
            Assert.Contains(declarations, item =>
                item.Kind == ModDependencyKind.Incompatible
                && item.TargetName == "Conflicting.Library");
            Assert.Contains(declarations, item =>
                item.Kind == ModDependencyKind.LoadPriority
                && item.TargetValue == "25");
            Assert.Contains(declarations, item =>
                item.Kind == ModDependencyKind.Game
                && item.TargetNamespace == "Fixture Studio"
                && item.TargetName == "Fixture Game");
            Assert.Contains(declarations, item =>
                item.Kind == ModDependencyKind.GameVersion
                && item.VersionRequirement == "1.2.3");
            Assert.Contains(declarations, item =>
                item.Kind == ModDependencyKind.Runtime
                && item.TargetValue == "IL2CPP");
            Assert.Contains(declarations, item =>
                item.Kind == ModDependencyKind.Platform
                && item.TargetValue == "WINDOWS_X64");
            Assert.Contains(declarations, item =>
                item.Kind == ModDependencyKind.LoaderVersion
                && item.TargetValue == "MelonLoader"
                && item.VersionRequirement == "1.2.3"
                && item.VersionConstraintKind == ModDependencyVersionConstraintKind.Minimum);
            Assert.Contains(declarations, item =>
                item.Kind == ModDependencyKind.LoaderVersion
                && item.VersionRequirement == "1.2.3.4"
                && item.VersionConstraintKind == ModDependencyVersionConstraintKind.Exact);
            Assert.Contains(declarations, item =>
                item.Kind == ModDependencyKind.LoaderBuild
                && item.TargetName == "MelonLoader"
                && item.TargetValue == "fixture-build-hash"
                && item.RawDeclaration.Contains("fixture-build-hash"));
            Assert.Contains(declarations, item =>
                item.Kind == ModDependencyKind.Required
                && item.TargetKind == ModDependencyTargetKind.Library
                && item.Confidence == ModIdentityConfidence.Inferred);
            Assert.DoesNotContain(declarations, item =>
                item.Source.Contains("/AssemblyReferences/Relay.Core", StringComparison.Ordinal));
            Assert.DoesNotContain(declarations, item =>
                item.TargetKind == ModDependencyTargetKind.Library
                && (item.TargetName?.StartsWith("System", StringComparison.OrdinalIgnoreCase) == true
                    || item.TargetName?.StartsWith("Unity", StringComparison.OrdinalIgnoreCase) == true));
            Assert.Contains(identity.Plugins, item => item.OriginalId == "fixture.second.bepin.guid");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("UnityTeam-UnityPackage", "UnityTeam-UnityPackage")]
    [InlineData("UnityPackage", null)]
    public async Task AnalyzerUsesThunderstoreDependencyParserForUnityPackages(string packageName, string? declaringPackage)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var extracted = Path.Combine(root, "extracted");
            Directory.CreateDirectory(extracted);
            await File.WriteAllTextAsync(
                Path.Combine(extracted, "manifest.json"),
                $$"""{"name":"{{packageName}}","version_number":"1.0.0","dependencies":["UnityTeam-Shared-2.0.0"]}""");
            var archive = CreateZipArchive(Path.Combine(root, "unity-package.zip"));

            var identity = await ModIdentityAnalyzer.AnalyzeAsync(
                new Game { Name = "Unity Game", InstallPath = root, EngineName = "UN" },
                Guid.NewGuid(),
                archive,
                extracted);

            var dependency = Assert.Single(identity.DependencyAnalysis.Declarations);
            Assert.Equal(ModDependencyAnalysisStatus.Succeeded, identity.DependencyAnalysis.Status);
            Assert.Equal(ModDependencyTargetKind.Package, dependency.TargetKind);
            Assert.Equal(declaringPackage, dependency.DeclaringPackageId);
            Assert.Null(dependency.DeclaringModId);
            Assert.Equal("UnityTeam-Shared", dependency.TargetPackageId);
            Assert.Null(dependency.TargetModId);
            Assert.Equal("2.0.0", dependency.TargetVersion);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task NamespacedThunderstoreManifestKeepsItsPackageIdentityAndDependency()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var extracted = Path.Combine(root, "extracted");
            Directory.CreateDirectory(extracted);
            await File.WriteAllTextAsync(
                Path.Combine(extracted, "manifest.json"),
                """
                {
                  "namespace": "xhayper",
                  "name": "COTL_API",
                  "version_number": "0.2.13",
                  "dependencies": ["BepInEx-BepInExPack_CultOfTheLamb-5.4.21"],
                  "website_url": "https://cotl-api.vercel.app/"
                }
                """);
            var archive = CreateZipArchive(Path.Combine(root, "cotl-api.zip"));

            var identity = await ModIdentityAnalyzer.AnalyzeAsync(
                new Game { Name = "Cult of the Lamb", InstallPath = root, EngineName = "UN" },
                Guid.NewGuid(),
                archive,
                extracted);

            var dependency = Assert.Single(identity.DependencyAnalysis.Declarations);
            Assert.Equal("xhayper-COTL_API", identity.OriginalId);
            Assert.Equal("COTL_API", identity.Name);
            Assert.Equal("0.2.13", identity.Version);
            Assert.Equal("https://cotl-api.vercel.app/", identity.SourceOrigin);
            Assert.Equal("UN", identity.Engine);
            Assert.Equal(ModDependencyTargetKind.Package, dependency.TargetKind);
            Assert.Equal("xhayper-COTL_API", dependency.DeclaringPackageId);
            Assert.Null(dependency.DeclaringModId);
            Assert.Equal("BepInEx-BepInExPack_CultOfTheLamb", dependency.TargetPackageId);
            Assert.Equal("5.4.21", dependency.TargetVersion);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void BepInExDependencyVersionSemanticsMatchLoaderMajorVersion()
    {
        Assert.Equal(
            ModDependencyVersionConstraintKind.Minimum,
            ModUnityDependencyAnalyzer.ClassifyBepInExVersionRequirement(5, "1.2.3"));
        Assert.Equal(
            ModDependencyVersionConstraintKind.Exact,
            ModUnityDependencyAnalyzer.ClassifyBepInExVersionRequirement(6, "1.2.3"));
        Assert.Equal(
            ModDependencyVersionConstraintKind.Exact,
            ModUnityDependencyAnalyzer.ClassifyBepInExVersionRequirement(6, "1.2.3-beta.1"));
        Assert.Equal(
            ModDependencyVersionConstraintKind.Range,
            ModUnityDependencyAnalyzer.ClassifyBepInExVersionRequirement(6, ">=1.2.3 <2.0.0"));
        Assert.Equal(
            ModDependencyVersionConstraintKind.Unknown,
            ModUnityDependencyAnalyzer.ClassifyBepInExVersionRequirement(null, "1.2.3"));
    }

    [Fact]
    public async Task AnalyzerReportsDamagedUnityDllMetadataInsteadOfReturningEmptySuccess()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var extracted = Path.Combine(root, "extracted");
            Directory.CreateDirectory(extracted);
            await File.WriteAllTextAsync(Path.Combine(extracted, "broken.dll"), "not a PE file");
            var archive = CreateZipArchive(Path.Combine(root, "broken.zip"));

            var identity = await ModIdentityAnalyzer.AnalyzeAsync(
                new Game { Name = "Unity Game", InstallPath = root, EngineName = "Unity" },
                Guid.NewGuid(),
                archive,
                extracted);

            Assert.Equal(ModDependencyAnalysisStatus.Failed, identity.DependencyAnalysis.Status);
            Assert.Contains(identity.DependencyAnalysis.Diagnostics, diagnostic =>
                diagnostic.Contains("broken.dll", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AnalyzerMarksMalformedMetadataUnknownAndDetectsChangedArchive()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var modDirectory = Path.Combine(root, "mod");
            var workDirectory = Path.Combine(modDirectory, "_work");
            Directory.CreateDirectory(workDirectory);
            await File.WriteAllTextAsync(Path.Combine(workDirectory, "manifest.json"), "{invalid");
            await File.WriteAllTextAsync(Path.Combine(workDirectory, "broken.dll"), "not a PE file");
            var archive = Path.Combine(modDirectory, "archive.zip");
            await File.WriteAllTextAsync(archive, "first");
            var game = new Game { Name = "Unknown", InstallPath = root };
            var mod = new Mod
            {
                GameId = game.Id,
                Name = "Archive",
                ArchivePath = archive
            };
            var identity = await ModIdentityAnalyzer.AnalyzeAsync(
                game,
                mod.Id,
                archive,
                workDirectory);

            Assert.Equal(ModIdentityConfidence.Unknown, identity.Confidence);
            Assert.NotNull(identity.MetadataWarning);
            Assert.True(ModIdentityAnalyzer.IsCurrent(identity, mod with { Identity = identity }));

            await File.WriteAllTextAsync(Path.Combine(workDirectory, "broken.dll"), "changed work content");
            Assert.False(ModIdentityAnalyzer.IsCurrent(identity, mod with { Identity = identity }));

            var refreshed = await ModIdentityAnalyzer.AnalyzeAsync(
                game,
                mod.Id,
                archive,
                workDirectory);
            Assert.True(ModIdentityAnalyzer.IsCurrent(refreshed, mod with { Identity = refreshed }));
            await File.WriteAllTextAsync(archive, "changed content");
            File.SetLastWriteTimeUtc(archive, DateTime.UtcNow.AddMinutes(2));
            Assert.False(ModIdentityAnalyzer.IsCurrent(refreshed, mod with { Identity = refreshed }));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("archive")]
    [InlineData("work")]
    public async Task ContentFreshnessDetectsChangesWithUnchangedSizeAndTimestamp(string changedPart)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var work = Path.Combine(root, "_work");
            Directory.CreateDirectory(work);
            await File.WriteAllTextAsync(
                Path.Combine(work, "manifest.json"),
                """{"namespace":"Team","name":"Fixture","version_number":"1.0.0","dependencies":[]}""");
            var payload = Path.Combine(work, "payload.dat");
            await File.WriteAllTextAsync(payload, "original");
            var archive = CreateZipArchive(Path.Combine(root, "fixture.zip"));
            var game = new Game { Name = "Fixture", InstallPath = root, EngineName = "GE" };
            var mod = new Mod { GameId = game.Id, Name = "Fixture", ArchivePath = archive };
            var identity = await ModIdentityAnalyzer.AnalyzeAsync(game, mod.Id, archive, work);
            mod = mod with { Identity = identity };
            Assert.True(ModIdentityAnalyzer.IsCurrent(identity, mod));
            Assert.True(await ModIdentityAnalyzer.IsContentCurrentAsync(mod, CancellationToken.None));

            var path = changedPart == "archive" ? archive : payload;
            var modified = await File.ReadAllBytesAsync(path);
            var lastWrite = File.GetLastWriteTimeUtc(path);
            modified[0] ^= 0x01;
            await File.WriteAllBytesAsync(path, modified);
            File.SetLastWriteTimeUtc(path, lastWrite);

            Assert.True(ModIdentityAnalyzer.IsCurrent(identity, mod));
            Assert.False(await ModIdentityAnalyzer.IsContentCurrentAsync(mod, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ContentFreshnessRejectsWorkDirectoriesBeyondAnalysisLimit()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var work = Path.Combine(root, "_work");
            Directory.CreateDirectory(work);
            await File.WriteAllTextAsync(
                Path.Combine(work, "manifest.json"),
                """{"namespace":"Team","name":"Fixture","version_number":"1.0.0","dependencies":[]}""");
            for (var index = 0; index < 511; index++)
                await File.WriteAllTextAsync(Path.Combine(work, $"{index:D3}.dat"), "x");
            var archive = CreateZipArchive(Path.Combine(root, "fixture.zip"));
            var game = new Game { Name = "Fixture", InstallPath = root, EngineName = "GE" };
            var mod = new Mod { GameId = game.Id, Name = "Fixture", ArchivePath = archive };
            mod = mod with { Identity = await ModIdentityAnalyzer.AnalyzeAsync(game, mod.Id, archive, work) };
            Assert.True(await ModIdentityAnalyzer.IsContentCurrentAsync(mod, CancellationToken.None));

            await File.WriteAllTextAsync(Path.Combine(work, "extra.dat"), "x");

            Assert.False(await ModIdentityAnalyzer.IsContentCurrentAsync(mod, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RepositoryPersistsIdentityAndMigratesLegacyModsWithoutChangingIds()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var paths = new AppDataPaths(root);
            await new SqliteDatabaseInitializer(paths).InitializeAsync();
            var game = new Game { Name = "Identity Game", InstallPath = root };
            await new SqliteGameRepository(paths).UpsertAsync(game);
            var archive = Path.Combine(root, "mod.zip");
            await File.WriteAllTextAsync(archive, "archive");
            var identity = new ModIdentity
            {
                RelayModId = Guid.NewGuid(),
                GameId = game.Id,
                OriginalId = "publisher.package",
                Name = "Package",
                Version = "1.0.0",
                ContentSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("archive"))).ToLowerInvariant(),
                ArchiveSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("archive"))).ToLowerInvariant(),
                WorkContentSignature = "fixture-signature",
                AnalyzedArchiveSize = new FileInfo(archive).Length,
                AnalyzedArchiveLastWriteUtc = new DateTimeOffset(File.GetLastWriteTimeUtc(archive), TimeSpan.Zero),
                MetadataSource = "manifest.json",
                Confidence = ModIdentityConfidence.Confirmed,
                Plugins =
                [
                    new ModPluginIdentity
                    {
                        OriginalId = "plugin.guid",
                        Name = "Plugin",
                        MetadataSource = "BepInPlugin",
                        Confidence = ModIdentityConfidence.Confirmed
                    }
                ],
                DependencyAnalysis = new ModDependencyAnalysis
                {
                    Status = ModDependencyAnalysisStatus.Succeeded,
                    ManifestCount = 1,
                    Declarations =
                    [
                        new ModDependencyDeclaration
                        {
                            Kind = ModDependencyKind.Required,
                            RawDeclaration = "Team-Base-2.0.0",
                            DeclaringPackageId = "Team-Package",
                            TargetKind = ModDependencyTargetKind.Package,
                            TargetPackageId = "Team-Base",
                            TargetVersion = "2.0.0",
                            VersionRequirement = ">=2.0.0",
                            VersionConstraintKind = ModDependencyVersionConstraintKind.Range,
                            TargetMustLoadBefore = true,
                            Source = "manifest.json#/dependencies/0",
                            Confidence = ModIdentityConfidence.Confirmed
                        }
                    ]
                }
            };
            var mod = new Mod
            {
                Id = identity.RelayModId,
                GameId = game.Id,
                Name = "Package",
                ArchivePath = archive,
                Identity = identity
            };
            var repository = new SqliteModRepository(paths);
            await repository.UpsertAsync(mod);

            var persisted = Assert.Single(await repository.GetByGameAsync(game.Id));
            Assert.Equal(mod.Id, persisted.Id);
            Assert.Equal(identity.OriginalId, persisted.Identity?.OriginalId);
            Assert.Equal(identity.ContentSha256, persisted.Identity?.ContentSha256);
            Assert.Equal("plugin.guid", Assert.Single(persisted.Identity!.Plugins).OriginalId);
            Assert.Equal(
                "Team-Base",
                Assert.Single(persisted.Identity.DependencyAnalysis.Declarations).TargetPackageId);
            var persistedDependency = Assert.Single(persisted.Identity.DependencyAnalysis.Declarations);
            Assert.Equal(ModDependencyTargetKind.Package, persistedDependency.TargetKind);
            Assert.Equal(ModDependencyVersionConstraintKind.Range, persistedDependency.VersionConstraintKind);
            Assert.True(persistedDependency.TargetMustLoadBefore);

            var legacyRoot = Path.Combine(root, "legacy");
            Directory.CreateDirectory(legacyRoot);
            var legacyPaths = new AppDataPaths(legacyRoot);
            legacyPaths.EnsureDirectories();
            var legacyGameId = Guid.NewGuid();
            var legacyModId = Guid.NewGuid();
            await using (var connection = new SqliteConnection($"Data Source={legacyPaths.DatabasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE Games (Id TEXT NOT NULL PRIMARY KEY);
                    CREATE TABLE Mods (
                        Id TEXT NOT NULL PRIMARY KEY,
                        GameId TEXT NOT NULL,
                        Name TEXT NOT NULL,
                        Version TEXT NULL,
                        ArchivePath TEXT NULL,
                        AddedAt TEXT NOT NULL,
                        FOREIGN KEY (GameId) REFERENCES Games (Id) ON DELETE CASCADE
                    );
                    INSERT INTO Games (Id) VALUES ($gameId);
                    INSERT INTO Mods (Id, GameId, Name, Version, ArchivePath, AddedAt)
                    VALUES ($modId, $gameId, 'Legacy Mod', NULL, NULL, $addedAt);
                    """;
                command.Parameters.AddWithValue("$gameId", legacyGameId.ToString("D"));
                command.Parameters.AddWithValue("$modId", legacyModId.ToString("D"));
                command.Parameters.AddWithValue("$addedAt", DateTimeOffset.UtcNow.ToString("O"));
                await command.ExecuteNonQueryAsync();
            }

            await new SqliteDatabaseInitializer(legacyPaths).InitializeAsync();
            var legacyMod = Assert.Single(await new SqliteModRepository(legacyPaths).GetByGameAsync(legacyGameId));
            Assert.Equal(legacyModId, legacyMod.Id);
            Assert.Null(legacyMod.Identity);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "RelayIdentityTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static string CreateZipArchive(
        string path,
        params (string Path, string Content)[] entries)
    {
        using var stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var (entryPath, content) in entries)
        {
            var entry = archive.CreateEntry(entryPath);
            using var writer = new StreamWriter(entry.Open());
            writer.Write(content);
        }

        return path;
    }

    private static string CreateZipArchiveWithFile(
        string path,
        string entryPath,
        string sourcePath)
    {
        using var stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        using var source = File.OpenRead(sourcePath);
        using var destination = archive.CreateEntry(entryPath).Open();
        source.CopyTo(destination);
        return path;
    }
}
}

namespace BepInEx
{
    [AttributeUsage(AttributeTargets.Class)]
    public sealed class BepInPluginAttribute(string guid, string name, string version) : Attribute
    {
        public string Guid { get; } = guid;
        public string PluginName { get; } = name;
        public string Version { get; } = version;
    }

    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
    public sealed class BepInDependencyAttribute : Attribute
    {
        public enum DependencyFlags
        {
            HardDependency = 1,
            SoftDependency = 2
        }

        public BepInDependencyAttribute(
            string guid,
            DependencyFlags flags = DependencyFlags.HardDependency)
        {
        }

        public BepInDependencyAttribute(string guid, string version)
        {
        }
    }

    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
    public sealed class BepInIncompatibilityAttribute : Attribute
    {
        public BepInIncompatibilityAttribute(string guid) => _ = guid;
    }

    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
    public sealed class BepInProcessAttribute : Attribute
    {
        public BepInProcessAttribute(string processName) => _ = processName;
    }
}

namespace MelonLoader
{
    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed class MelonInfoAttribute(Type type, string name, string version, string author, string downloadLink) : Attribute
    {
        public Type PluginType { get; } = type;
        public string PluginName { get; } = name;
        public string Version { get; } = version;
        public string Author { get; } = author;
        public string DownloadLink { get; } = downloadLink;
    }

    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed class MelonIDAttribute(string id) : Attribute
    {
        public string Id { get; } = id;
    }

    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed class MelonAdditionalDependenciesAttribute : Attribute
    {
        public MelonAdditionalDependenciesAttribute(params string[] assemblyNames) => _ = assemblyNames;
    }

    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed class MelonOptionalDependenciesAttribute : Attribute
    {
        public MelonOptionalDependenciesAttribute(params string[] assemblyNames) => _ = assemblyNames;
    }

    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed class MelonIncompatibleAssembliesAttribute : Attribute
    {
        public MelonIncompatibleAssembliesAttribute(params string[] assemblyNames) => _ = assemblyNames;
    }

    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed class MelonPriorityAttribute : Attribute
    {
        public MelonPriorityAttribute(int priority) => _ = priority;
    }

    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    public sealed class MelonGameAttribute : Attribute
    {
        public MelonGameAttribute(string developer, string name)
        {
            _ = developer;
            _ = name;
        }
    }

    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed class MelonGameVersionAttribute : Attribute
    {
        public MelonGameVersionAttribute(string version) => _ = version;
    }

    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed class MelonPlatformDomainAttribute : Attribute
    {
        public enum CompatibleDomains
        {
            UNIVERSAL,
            MONO,
            IL2CPP
        }

        public MelonPlatformDomainAttribute(CompatibleDomains domain)
        {
        }
    }

    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed class MelonPlatformAttribute : Attribute
    {
        public enum CompatiblePlatforms
        {
            UNIVERSAL,
            WINDOWS_X86,
            WINDOWS_X64,
            ANDROID,
            LINUX,
            MAC
        }

        public MelonPlatformAttribute(params CompatiblePlatforms[] platforms)
        {
        }
    }

    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    public sealed class VerifyLoaderVersionAttribute : Attribute
    {
        public VerifyLoaderVersionAttribute(int major, int minor, int patch, bool isMinimum)
        {
        }

        public VerifyLoaderVersionAttribute(int major, int minor, int patch, int revision)
        {
        }
    }

    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed class VerifyLoaderBuildAttribute : Attribute
    {
        public VerifyLoaderBuildAttribute(string hashCode) => _ = hashCode;
    }
}

namespace Relay.Tests.Infrastructure
{
    [BepInEx.BepInPlugin("fixture.bepinex.guid", "Fixture Plugin", "1.2.3")]
    [BepInEx.BepInDependency("fixture.required", BepInEx.BepInDependencyAttribute.DependencyFlags.HardDependency)]
    [BepInEx.BepInDependency("fixture.optional", BepInEx.BepInDependencyAttribute.DependencyFlags.SoftDependency)]
    [BepInEx.BepInDependency("fixture.minimum", "1.2.3")]
    [BepInEx.BepInDependency("fixture.bepinex.guid", BepInEx.BepInDependencyAttribute.DependencyFlags.HardDependency)]
    [BepInEx.BepInIncompatibility("fixture.incompatible")]
    [BepInEx.BepInProcess("FixtureGame.exe")]
    public sealed class IdentityFixturePlugin
    {
    }

    [BepInEx.BepInPlugin("fixture.second.bepin.guid", "Second Fixture Plugin", "2.0.0")]
    public sealed class SecondIdentityFixturePlugin
    {
    }
}
