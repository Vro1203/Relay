using Relay.App.ViewModels;
using Relay.Core.Models;
using Xunit;

namespace Relay.Tests.Interface;

public sealed class NotificationPresentationTests
{
    [Fact]
    public void UpdateAvailabilityAndIncompatibilityUseDifferentTitles()
    {
        var available = CreateUpdate(ModUpdateStatus.UpdateAvailable);
        var incompatible = CreateUpdate(
            ModUpdateStatus.UpdateAvailable,
            gameCompatibility: ModUpdateCompatibility.Incompatible);

        Assert.Equal("Dostępna aktualizacja moda", available.DisplayTitle);
        Assert.Equal("Niezgodna wersja moda", incompatible.DisplayTitle);
        Assert.Contains("1.2.0 → 1.4.0", available.ListCause);
        Assert.Contains("OTWÓRZ STRONĘ", available.RecommendedAction);
        Assert.DoesNotContain("przycisku aktualizacji", available.RecommendedAction, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(ModDependencyCheckStatus.Missing, ModDependencyKind.Required, ModDependencyTargetKind.Mod, "Brakuje wymaganego moda")]
    [InlineData(ModDependencyCheckStatus.Disabled, ModDependencyKind.Required, ModDependencyTargetKind.Mod, "Wymagany mod jest wyłączony")]
    [InlineData(ModDependencyCheckStatus.Missing, ModDependencyKind.LoaderVersion, ModDependencyTargetKind.Loader, "Brak wymaganego mod loadera")]
    [InlineData(ModDependencyCheckStatus.VersionMismatch, ModDependencyKind.GameVersion, ModDependencyTargetKind.Game, "Mod niezgodny z grą")]
    [InlineData(ModDependencyCheckStatus.VersionMismatch, ModDependencyKind.Required, ModDependencyTargetKind.Mod, "Niezgodna wersja moda")]
    [InlineData(ModDependencyCheckStatus.Unknown, ModDependencyKind.Analysis, ModDependencyTargetKind.Mod, "Nie udało się przeprowadzić weryfikacji")]
    public void DependencyFindingsGetSpecificTitles(
        ModDependencyCheckStatus status,
        ModDependencyKind kind,
        ModDependencyTargetKind targetKind,
        string expectedTitle)
    {
        var notification = CreateDependency(status, kind, targetKind);

        Assert.Equal(expectedTitle, notification.DisplayTitle);
        Assert.DoesNotContain("zależno", notification.DisplayTitle, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Duży", notification.DisplayTitle);
        Assert.DoesNotContain("Średni", notification.DisplayTitle);
        Assert.DoesNotContain("Mały", notification.DisplayTitle);
    }

    [Theory]
    [InlineData(ModDependencyCheckStatus.Missing, "Brak wymaganego mod loadera")]
    [InlineData(ModDependencyCheckStatus.VersionMismatch, "Niezgodna wersja mod loadera")]
    [InlineData(ModDependencyCheckStatus.OptionalMissing, "Informacja o modzie")]
    [InlineData(ModDependencyCheckStatus.Unknown, "Nie udało się przeprowadzić weryfikacji")]
    public void LoaderNotificationsDistinguishMissingMismatchAndUncertainEvidence(
        ModDependencyCheckStatus status, string expectedTitle)
    {
        var notification = CreateDependency(
            status, ModDependencyKind.LoaderVersion, ModDependencyTargetKind.Loader,
            actualVersion: "1.0", requiredVersion: "2.0");

        Assert.Equal(expectedTitle, notification.DisplayTitle);
        if (status == ModDependencyCheckStatus.VersionMismatch)
            Assert.Contains("wersj", notification.RecommendedAction, StringComparison.OrdinalIgnoreCase);
        if (status is ModDependencyCheckStatus.Unknown or ModDependencyCheckStatus.OptionalMissing)
            Assert.DoesNotContain("instalacji", notification.RecommendedAction, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("BackupFolderMissing", "Brakuje kopii zapasowej")]
    [InlineData("RequiredBackupMissing", "Brakuje kopii zapasowej")]
    [InlineData("BackupHashMissing", "Nie udało się zweryfikować kopii zapasowej")]
    [InlineData("BackupFileUnreadable", "Nie udało się zweryfikować kopii zapasowej")]
    [InlineData("BackupHashMismatch", "Uszkodzona kopia zapasowa")]
    public void BackupNotificationTitleReflectsEvidence(string code, string expected)
    {
        var notification = new RelayNotification("old", "Backup evidence.", DateTimeOffset.UtcNow)
        {
            VerificationCode = code
        };

        Assert.Equal(expected, notification.DisplayTitle);
    }

    [Fact]
    public void OlderMinimumVersionIsDistinctFromOtherVersionMismatch()
    {
        var outdated = CreateDependency(
            ModDependencyCheckStatus.VersionMismatch,
            ModDependencyKind.Required,
            ModDependencyTargetKind.Mod,
            actualVersion: "1.2.0",
            requiredVersion: "2.0.0",
            constraint: ModDependencyVersionConstraintKind.Minimum);

        Assert.Equal("Nieaktualna wersja moda", outdated.DisplayTitle);
        Assert.Contains("Wymagana wersja: 2.0.0", outdated.WhatHappened);
        Assert.Contains("Wykryta wersja: 1.2.0", outdated.WhatHappened);
    }

    [Fact]
    public void ConflictAndThreatTitlesAreHumanReadable()
    {
        var conflict = new RelayNotification("old", "Reason from check", DateTimeOffset.UtcNow)
        {
            Conflict = new ModConflictCheckFinding
            {
                EdgeId = Guid.NewGuid(),
                State = ModConflictState.PotentialConflict,
                Reason = "Possible shared resource",
                Severity = ModConflictSeverity.Medium,
                Confidence = ModConflictConfidence.Low,
                Source = "CHECK",
                Scope = ModConflictScope.Potential,
                IsActiveConflict = true
            }
        };
        var threat = new RelayNotification(
            "SHIELD wykrył zagrożenie",
            "Defender detected a threat",
            DateTimeOffset.UtcNow,
            IsVirusNotification: true);

        Assert.Equal("Potencjalny konflikt modów", conflict.DisplayTitle);
        Assert.Equal("Wykryto zagrożenie", threat.DisplayTitle);
        Assert.Contains("SMART RECOMMENDATION", conflict.RecommendedAction);
    }

    [Fact]
    public void ConfirmedDependencyMatchOffersItsNamePlatformVersionAndOfficialAction()
    {
        var notification = CreateDependency(
            ModDependencyCheckStatus.Missing,
            ModDependencyKind.Required,
            ModDependencyTargetKind.Mod,
            requiredVersion: "2.0.0");
        var dependency = notification.Dependency! with
        {
            SmartMatches =
            [
                new SmartDependencyMatch
                {
                    Name = "Required plugin",
                    Platform = ConnectPlatform.Thunderstore,
                    RequiredVersion = "2.0.0",
                    PlatformGameId = "test",
                    PackageId = "Team-Required",
                    OfficialPageUrl = "https://thunderstore.io/c/test/p/Team/Required/",
                    RecognitionStatus = SmartDependencyRecognitionStatus.Confirmed
                }
            ]
        };
        notification = notification with { Dependency = dependency };

        Assert.Contains("Required plugin", notification.RecommendedAction);
        Assert.Contains("THUNDERSTORE", notification.RecommendedAction);
        Assert.Contains("2.0.0", notification.RecommendedAction);
        Assert.Contains("OTWÓRZ STRONĘ", notification.RecommendedAction);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://example.com/Team/Required")]
    [InlineData("https://thunderstore.io/c/test/p/Other/Required/")]
    public void ConfirmedDependencyWithoutMatchingOfficialPageDoesNotOfferOpenAction(string? page)
    {
        var notification = CreateDependency(
            ModDependencyCheckStatus.Missing, ModDependencyKind.Required, ModDependencyTargetKind.Mod);
        var match = new SmartDependencyMatch
        {
            Name = "Required plugin",
            Platform = ConnectPlatform.Thunderstore,
            PlatformGameId = "test",
            PackageId = "Team-Required",
            OfficialPageUrl = page,
            RecognitionStatus = SmartDependencyRecognitionStatus.Confirmed
        };
        notification = notification with
        {
            Dependency = notification.Dependency! with { SmartMatches = [match] }
        };

        Assert.False(match.CanOpenOfficialPage);
        Assert.DoesNotContain("OTWÓRZ STRONĘ", notification.RecommendedAction);
        Assert.Contains("Nie potwierdzono", notification.RecommendedAction);
    }

    [Fact]
    public void UpdateWithoutPageDoesNotOfferAnUnavailablePageAction()
    {
        var update = CreateUpdate(ModUpdateStatus.UpdateAvailable);
        update = update with { Update = update.Update! with { UpdateUrl = null } };

        Assert.False(update.HasUpdatePage);
        Assert.DoesNotContain("OTWÓRZ STRONĘ", update.RecommendedAction);
    }

    [Fact]
    public void UpdateCheckFailureAndWrongGameHaveDistinctProblemTitles()
    {
        var failedCheck = CreateUpdate(ModUpdateStatus.CheckFailed);
        var wrongGame = new RelayNotification(
            "Niezgodność gry",
            "Official evidence says this mod targets Example Game.",
            DateTimeOffset.UtcNow,
            "Readable mod")
        {
            GameName = "Current game",
            OperationReason = "Official evidence says this mod targets Example Game."
        };

        Assert.Equal("Nie udało się przeprowadzić weryfikacji", failedCheck.DisplayTitle);
        Assert.Equal("Mod niezgodny z grą", wrongGame.DisplayTitle);
        Assert.Contains("Example Game", wrongGame.WhatHappened);
    }

    [Fact]
    public void InstallFailureDoesNotRecommendUnrelatedGenericTroubleshooting()
    {
        var notification = new RelayNotification(
            "BŁĄD INSTALACJI",
            "Deployment transaction failed",
            DateTimeOffset.UtcNow,
            "Example mod",
            DefenderAction: "Rollback completed.")
        {
            IsInstallationFailure = true
        };

        Assert.Equal("Nieudana instalacja moda", notification.DisplayTitle);
        Assert.Contains("Rollback completed.", notification.WhatHappened);
        Assert.DoesNotContain("wolne miejsce", notification.RecommendedAction, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("dziennik", notification.RecommendedAction, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UpdateBackupArchiveDuplicateAndRestoreFindingsUseSpecificTitles()
    {
        var updateFailure = new RelayNotification("old", "Update failed.", DateTimeOffset.UtcNow)
        {
            IsUpdateFailure = true
        };
        var backup = new RelayNotification("old", "Backup changed.", DateTimeOffset.UtcNow)
        {
            VerificationCode = "BackupFileChanged"
        };
        var archive = new RelayNotification("old", "Archive changed.", DateTimeOffset.UtcNow)
        {
            VerificationCode = "ModArchiveFileChanged"
        };
        var duplicate = new RelayNotification("Wykryto duplikat moda", "Duplicate evidence.", DateTimeOffset.UtcNow);
        var restored = new RelayNotification("Przywrócono poprzednią wersję moda", "Restore verified.", DateTimeOffset.UtcNow);

        Assert.Equal("Nieudana aktualizacja moda", updateFailure.DisplayTitle);
        Assert.Equal("Uszkodzona kopia zapasowa", backup.DisplayTitle);
        Assert.Equal("Uszkodzone pliki moda", archive.DisplayTitle);
        Assert.Equal("Wykryto duplikat moda", duplicate.DisplayTitle);
        Assert.Equal("Przywrócono poprzednią wersję moda", restored.DisplayTitle);
    }

    [Fact]
    public void NotificationListIncludesGameModAndConciseCause()
    {
        var notification = new RelayNotification(
            "old",
            "A specific operation failed.",
            DateTimeOffset.UtcNow,
            "Readable mod")
        {
            GameName = "Readable game",
            OperationReason = "A specific operation failed."
        };

        Assert.Equal("Readable game · Readable mod", notification.ContextSummary);
        Assert.Equal("A specific operation failed.", notification.ListCause);
        Assert.Contains("Przeczytanie lub zignorowanie", notification.UsefulInformation);
    }

    private static RelayNotification CreateUpdate(
        ModUpdateStatus status,
        ModUpdateCompatibility gameCompatibility = ModUpdateCompatibility.Compatible) =>
        new("old", "Update detail", DateTimeOffset.UtcNow)
        {
            Update = new ModUpdateNotification
            {
                Id = "update",
                GameId = Guid.NewGuid(),
                ModId = Guid.NewGuid(),
                GameName = "Test game",
                ModName = "Readable mod",
                Platform = ConnectPlatform.NexusMods,
                SourceSignature = "source",
                InstalledVersion = "1.2.0",
                AvailableVersion = "1.4.0",
                UpdateUrl = "https://www.nexusmods.com/skyrim/mods/321",
                Status = status,
                GameCompatibility = gameCompatibility
            }
        };

    private static RelayNotification CreateDependency(
        ModDependencyCheckStatus status,
        ModDependencyKind kind,
        ModDependencyTargetKind targetKind,
        string? actualVersion = null,
        string? requiredVersion = null,
        ModDependencyVersionConstraintKind constraint = ModDependencyVersionConstraintKind.Unknown)
    {
        var gameId = Guid.NewGuid();
        var modId = Guid.NewGuid();
        var result = new ModDependencyCheckResult
        {
            GameId = gameId,
            RootModId = modId,
            DeclaringModId = modId,
            Status = status,
            Kind = kind,
            TargetKind = targetKind,
            TargetIdentifier = "dependency-id",
            RequiredVersion = requiredVersion,
            ActualVersion = actualVersion,
            VersionConstraintKind = constraint,
            RawDeclaration = "dependency-id",
            Source = "fixture",
            Reason = "The check returned this result.",
            IsProblem = true
        };
        var now = DateTimeOffset.UtcNow;
        var dependency = new DependencyNotification
        {
            Id = "notification",
            GameId = gameId,
            ModId = modId,
            GameName = "Test game",
            ModName = "Readable mod",
            Severity = DependencyNotificationSeverity.High,
            Result = result,
            IsActive = true,
            IsRead = false,
            FirstSeenAt = now,
            UpdatedAt = now
        };
        return new RelayNotification("old", "Dependency detail", now)
        {
            Dependency = dependency
        };
    }
}
