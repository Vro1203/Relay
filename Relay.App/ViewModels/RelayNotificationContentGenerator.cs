using Relay.Core.Models;

namespace Relay.App.ViewModels;

public sealed record RelayNotificationPresentation(
    string Title,
    string ListCause,
    string WhatHappened,
    string RecommendedAction);

public static class RelayNotificationContentGenerator
{
    public static RelayNotificationPresentation Create(RelayNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        return new RelayNotificationPresentation(
            GetTitle(notification),
            GetListCause(notification),
            GetWhatHappened(notification),
            GetRecommendedAction(notification));
    }

    private static string GetTitle(RelayNotification notification)
    {
        if (notification.Diagnostic is { } diagnostic)
        {
            return diagnostic.Kind switch
            {
                DiagnosticProblemKind.InstallationFailure => "Nieudana instalacja moda",
                DiagnosticProblemKind.UpdateFailure => "Nieudana aktualizacja moda",
                DiagnosticProblemKind.MissingFile =>
                    diagnostic.ModNames.Count > 0 ? "Wykryto problem z modem" : "Wykryto problem z grą",
                DiagnosticProblemKind.CorruptFile =>
                    diagnostic.ModNames.Count > 0 ? "Uszkodzone pliki moda" : "Wykryto problem z grą",
                DiagnosticProblemKind.PluginLoadFailure => "Nie udało się załadować moda",
                DiagnosticProblemKind.LoaderFailure => "Problem z mod loaderem",
                DiagnosticProblemKind.ActivationFailure => "Nie udało się aktywować moda",
                DiagnosticProblemKind.BackupFailure => "Nie udało się wykonać kopii zapasowej",
                DiagnosticProblemKind.RollbackFailure => "Nie udało się cofnąć operacji",
                DiagnosticProblemKind.SqliteFailure => "Błąd bazy danych Relay",
                DiagnosticProblemKind.ApiFailure => "Problem z połączeniem API",
                DiagnosticProblemKind.BackgroundVerificationFailure => "Problem z weryfikacją w tle",
                DiagnosticProblemKind.LongRunningOperation => "Operacja trwa zbyt długo",
                DiagnosticProblemKind.GameLogError when diagnostic.Confidence == DiagnosticCauseConfidence.Confirmed =>
                    "Wykryto przyczynę awarii gry",
                _ => diagnostic.ModNames.Count > 0 ? "Wykryto problem z modem" : "Wykryto problem z grą"
            };
        }

        if (notification.IsVirusNotification)
            return "Wykryto zagrożenie";

        if (notification.IsInstallationFailure)
            return "Nieudana instalacja moda";

        if (notification.IsUpdateFailure)
            return "Nieudana aktualizacja moda";

        if (notification.Update is { } update)
        {
            if (update.Status == ModUpdateStatus.CheckFailed)
                return "Nie udało się przeprowadzić weryfikacji";
            if (update.Status == ModUpdateStatus.Incompatible
                || update.GameCompatibility == ModUpdateCompatibility.Incompatible
                || update.LoaderCompatibility == ModUpdateCompatibility.Incompatible)
            {
                return "Niezgodna wersja moda";
            }
            return update.Status == ModUpdateStatus.UpdateAvailable
                ? "Dostępna aktualizacja moda"
                : "Nie udało się przeprowadzić weryfikacji";
        }

        if (notification.Conflict is { } conflict)
            return conflict.State switch
            {
                ModConflictState.FileConflict or ModConflictState.DeclaredConflict =>
                    "Wykryto konflikt modów",
                ModConflictState.PotentialConflict or ModConflictState.Unknown =>
                    "Potencjalny konflikt modów",
                _ => "Informacja o modzie"
            };

        if (notification.Dependency is { } dependency)
        {
            if (dependency.LoadOrderIssue is { } orderIssue)
                return orderIssue.Kind == ModLoadOrderIssueKind.CannotDetermine
                    ? "Nie udało się przeprowadzić weryfikacji"
                    : "Wykryto konflikt modów";
            if (dependency.Result is not { } result)
                return "Nie udało się przeprowadzić weryfikacji";
            if (result.Kind == ModDependencyKind.Analysis
                || result.Status is ModDependencyCheckStatus.Unknown or ModDependencyCheckStatus.Ambiguous)
            {
                return "Nie udało się przeprowadzić weryfikacji";
            }
            if (result.Status == ModDependencyCheckStatus.OptionalMissing)
                return "Informacja o modzie";
            if (result.Kind == ModDependencyKind.GameVersion
                || (result.TargetKind == ModDependencyTargetKind.Game
                    && result.Status == ModDependencyCheckStatus.VersionMismatch))
            {
                return "Mod niezgodny z grą";
            }
            if (result.Kind == ModDependencyKind.LoaderVersion
                || result.Kind == ModDependencyKind.LoaderBuild
                || result.TargetKind == ModDependencyTargetKind.Loader)
            {
                return result.Status == ModDependencyCheckStatus.VersionMismatch
                    ? "Niezgodna wersja mod loadera"
                    : "Brak wymaganego mod loadera";
            }
            if (result.Kind == ModDependencyKind.Incompatible
                || result.Status == ModDependencyCheckStatus.Conflict)
            {
                return "Wykryto konflikt modów";
            }
            return result.Status switch
            {
                ModDependencyCheckStatus.Missing => "Brakuje wymaganego moda",
                ModDependencyCheckStatus.Disabled => "Wymagany mod jest wyłączony",
                ModDependencyCheckStatus.VersionMismatch when IsOlderMinimumVersion(result) =>
                    "Nieaktualna wersja moda",
                ModDependencyCheckStatus.VersionMismatch => "Niezgodna wersja moda",
                ModDependencyCheckStatus.OptionalMissing => "Informacja o modzie",
                _ => "Nie udało się przeprowadzić weryfikacji"
            };
        }

        if (notification.VerificationCode is not null)
        {
            if (notification.VerificationCode.Contains("Backup", StringComparison.OrdinalIgnoreCase))
                return notification.VerificationCode switch
                {
                    "BackupFolderMissing" or "BackupFileMissing" or "RequiredBackupMissing" =>
                        "Brakuje kopii zapasowej",
                    "BackupFileChanged" or "BackupHashMismatch" => "Uszkodzona kopia zapasowa",
                    _ => "Nie udało się zweryfikować kopii zapasowej"
                };
            if (notification.VerificationCode.StartsWith("ModArchive", StringComparison.OrdinalIgnoreCase)
                || notification.VerificationCode.StartsWith("Deployment", StringComparison.OrdinalIgnoreCase)
                || notification.VerificationCode is "ActiveDeploymentMissing" or "ModStorageFileMissing" or "HardlinkInvalid")
            {
                return "Uszkodzone pliki moda";
            }
            if (notification.VerificationCode.StartsWith("Bag", StringComparison.OrdinalIgnoreCase))
                return "Wykryto różnicę w BAG";
            return "Nie udało się przeprowadzić weryfikacji";
        }

        var title = notification.Title;
        if (ContainsAny(title, "Niezgodność gry", "inny tytuł gry"))
            return "Mod niezgodny z grą";
        if (ContainsAny(title, "duplikat"))
            return "Wykryto duplikat moda";
        if (ContainsAny(title, "aktualiz", "update") && ContainsAny(title, "nie uda", "błąd", "nie powiod"))
            return "Nieudana aktualizacja moda";
        if (ContainsAny(title, "instal", "import") && ContainsAny(title, "nie uda", "błąd", "nie powiod"))
            return "Nieudana instalacja moda";
        if (ContainsAny(title, "przywrócono poprzednią wersję"))
            return "Przywrócono poprzednią wersję moda";
        if (ContainsAny(title, "kopia zapasowa") && ContainsAny(title, "uszkod", "błąd"))
            return "Uszkodzona kopia zapasowa";
        if (ContainsAny(title, "uszkodzone pliki moda", "pliki moda są uszkodzone"))
            return "Uszkodzone pliki moda";
        if (ContainsAny(title, "wymagany mod jest wyłączony", "wyłączona zależność"))
            return "Wymagany mod jest wyłączony";
        if (ContainsAny(title, "brakuje wymaganego moda", "brak wymaganego moda"))
            return "Brakuje wymaganego moda";
        if (ContainsAny(title, "weryfikac", "sprawdzen", "analiz"))
            return "Nie udało się przeprowadzić weryfikacji";
        return title;
    }

    private static string GetListCause(RelayNotification notification)
    {
        if (notification.Diagnostic is { } diagnostic)
            return diagnostic.Cause;

        if (notification.Update is { } update)
        {
            return update.Status switch
            {
                ModUpdateStatus.CheckFailed => "Nie udało się potwierdzić bieżącego stanu aktualizacji.",
                ModUpdateStatus.UpdateAvailable when HasText(update.InstalledVersion)
                    && HasText(update.AvailableVersion) =>
                    $"Wersja {update.InstalledVersion} → {update.AvailableVersion}.",
                ModUpdateStatus.Incompatible => "Wykryto niezgodność wersji.",
                _ => "Dostępne dane aktualizacji wymagają sprawdzenia."
            };
        }

        if (notification.Conflict is { } conflict)
            return conflict.Reason;

        if (notification.BagName is { Length: > 0 } bagName)
            return $"{bagName}: {FirstMeaningfulLine(notification.Message)}";

        if (notification.Dependency is { } dependency)
        {
            if (dependency.LoadOrderIssue is { } loadOrder)
                return loadOrder.Reason;
            if (dependency.Result is { } result)
            {
                return result.Status switch
                {
                    ModDependencyCheckStatus.Missing => "CHECK nie znalazł wymaganego elementu.",
                    ModDependencyCheckStatus.Disabled => "Wymagany mod jest wyłączony.",
                    ModDependencyCheckStatus.VersionMismatch => "Wykryta wersja nie spełnia wymogu.",
                    ModDependencyCheckStatus.OptionalMissing => "Opcjonalny element nie jest dostępny.",
                    ModDependencyCheckStatus.Conflict => "Wykryto sprzeczne wymagania modów.",
                    ModDependencyCheckStatus.Ambiguous => "Nie można jednoznacznie ustalić właściwego moda.",
                    ModDependencyCheckStatus.Satisfied => "Wymaganie jest spełnione.",
                    _ => result.Reason
                };
            }
        }

        if (notification.IsVirusNotification)
            return HasText(notification.Reason) && notification.Reason != "Nie podano w komunikacie Defendera"
                ? notification.Reason
                : "R SHIELD zgłosił zagrożenie.";

        if (HasText(notification.OperationReason))
            return notification.OperationReason!;
        if (notification.IsInstallationFailure || notification.IsUpdateFailure)
            return notification.Message;
        return FirstMeaningfulLine(notification.Message);
    }

    private static string GetWhatHappened(RelayNotification notification)
    {
        if (notification.Diagnostic is { } diagnostic)
        {
            var linkedMods = diagnostic.ModNames.Count == 0
                ? "Nie ustalono powiązanego moda."
                : $"Powiązane mody: {string.Join(", ", diagnostic.ModNames)}.";
            var certainty = diagnostic.Confidence switch
            {
                DiagnosticCauseConfidence.Confirmed => "Potwierdzona przyczyna",
                DiagnosticCauseConfidence.Probable => "Prawdopodobna przyczyna",
                _ => "Przyczyna nieznana"
            };
            return $"{diagnostic.WhatHappened}\n{linkedMods}\n{certainty}: {diagnostic.Cause}\n"
                + $"Możliwe konsekwencje: {diagnostic.Consequences}";
        }

        if (notification.Update is { } update)
        {
            if (update.Status == ModUpdateStatus.CheckFailed)
            {
                return $"{update.GameName} · {update.ModName}: nie udało się potwierdzić bieżącego stanu aktualizacji. "
                    + "Relay nie uznaje tego wyniku za brak aktualizacji.";
            }

            var result = $"{update.GameName} · {update.ModName}: wersja zainstalowana "
                + $"{DisplayVersion(update.InstalledVersion)}; dostępna {DisplayVersion(update.AvailableVersion)}.";
            if (update.GameCompatibility == ModUpdateCompatibility.Incompatible
                || update.LoaderCompatibility == ModUpdateCompatibility.Incompatible
                || update.Status == ModUpdateStatus.Incompatible)
            {
                return result + "\nDane źródłowe wskazują niezgodność wersji z grą lub loaderem.";
            }
            return result + "\nSamo wykrycie aktualizacji nie zmienia plików moda.";
        }

        if (notification.Conflict is { } conflict)
        {
            return $"W grze {notification.GameName ?? "wybranej gry"} wykryto: {conflict.Reason}\n"
                + "Relay nie zmienia konfiguracji przez samo otwarcie powiadomienia. Szczegóły i SMART RECOMMENDATION "
                + "są dostępne w ekranie rozstrzygania konfliktu.";
        }

        if (notification.Dependency is { } dependency)
        {
            if (dependency.LoadOrderIssue is { } order)
                return $"{dependency.GameName} · {string.Join(", ", order.ModNames)}: {order.Reason}\n{order.Action}";
            if (dependency.Result is { } result)
            {
                var previous = dependency.IsActive ? string.Empty : "Wcześniejsze zgłoszenie: ";
                var finding = result.Kind == ModDependencyKind.Analysis
                    ? $"Analiza moda {dependency.ModName}: {RelayNotification.DescribeAnalysisStatus(result.AnalysisStatus)}."
                    : $"{dependency.GameName} · {dependency.ModName}: {StatusDescription(result)}";
                if (HasText(notification.TargetModName))
                    finding += $"\nWymagany mod: {notification.TargetModName}.";
                if (HasText(result.RequiredVersion))
                    finding += $"\nWymagana wersja: {result.RequiredVersion}.";
                if (HasText(result.ActualVersion))
                    finding += $"\nWykryta wersja: {result.ActualVersion}.";
                if (dependency.IsActivationAttempt)
                    finding += "\nRELAY zablokował próbę aktywacji; mod nie został aktywowany.";
                else if (result.IsProblem)
                    finding += "\nCHECK wykrył ten wynik; samo powiadomienie nie zmieniło plików.";
                return previous + finding;
            }
        }

        if (notification.IsVirusNotification)
            return notification.Message;

        if (notification.IsInstallationFailure || notification.IsUpdateFailure)
            return $"{(notification.IsUpdateFailure ? "Aktualizacja" : "Instalacja")} moda {notification.ModName} nie powiodła się.\n"
                + $"Przyczyna: {notification.Reason}\n"
                + $"Stan rollbacku: {notification.DefenderAction}";

        if (HasText(notification.OperationReason))
        {
            return string.Join(Environment.NewLine, new[]
            {
                notification.GameName is null ? null : $"Gra: {notification.GameName}",
                notification.ModName is null ? null : $"Mod: {notification.ModName}",
                $"Przyczyna: {notification.OperationReason}",
                HasText(notification.OperationAction) ? $"Czynność Relay: {notification.OperationAction}" : null
            }.OfType<string>());
        }

        return notification.Message;
    }

    private static string GetRecommendedAction(RelayNotification notification)
    {
        if (notification.SmartRepair is { } repair)
        {
            if (repair.Status == SmartRepairStatus.Ready)
                return $"SMART REPAIR: {repair.Reason}\n"
                    + string.Join("\n", repair.PossibleSolutions);
            if (repair.Status == SmartRepairStatus.ManualRequired)
                return "Automatyczna naprawa nie jest możliwa. "
                    + string.Join(" ", repair.PossibleSolutions);
        }
        if (notification.Diagnostic is { } diagnostic)
            return diagnostic.PossibleSolutions.Count > 0
                ? string.Join(Environment.NewLine, diagnostic.PossibleSolutions)
                : "Sprawdź źródłowe dowody. Relay nie wykonał automatycznej naprawy.";

        if (notification.Update is { } update)
        {
            if (update.Status == ModUpdateStatus.CheckFailed)
                return "Sprawdź szczegóły źródłowe i ponów weryfikację, gdy platforma będzie dostępna. Relay nie potwierdził ani nie zastosował aktualizacji.";
            if (update.Status == ModUpdateStatus.Incompatible
                || update.GameCompatibility == ModUpdateCompatibility.Incompatible
                || update.LoaderCompatibility == ModUpdateCompatibility.Incompatible)
            {
                return "Nie stosuj tej wersji jako zgodnej. Wybierz wersję pasującą do gry i loadera; Relay wyświetla zgodność otrzymaną ze źródła.";
            }
            var pageAction = notification.HasUpdatePage
                ? "Użyj OTWÓRZ STRONĘ, aby sprawdzić informacje po ponownej weryfikacji źródła. "
                : "Nie ma dostępnego odnośnika do strony; sprawdź źródło w CONNECT. ";
            return pageAction
                + "To powiadomienie nie stosuje aktualizacji; Relay nie pobiera ani nie instaluje jej automatycznie.";
        }

        if (notification.Conflict is { } conflict)
        {
            return conflict.State == ModConflictState.PotentialConflict
                ? "Sprawdź poziom pewności i SMART RECOMMENDATION. Zastosowanie propozycji wymaga Twojego potwierdzenia; NIC NIE RÓB nie zmienia konfiguracji."
                : "Porównaj nazwy, wersje i dowody w SMART RECOMMENDATION. ZASTOSUJ zmienia aktywność dopiero po Twoim potwierdzeniu; NIC NIE RÓB pozostawia stan bez zmian.";
        }

        if (notification.Dependency is { } dependency)
        {
            if (dependency.LoadOrderIssue is { Kind: not ModLoadOrderIssueKind.CannotDetermine } order)
                return order.Action;
            if (dependency.LoadOrderIssue is not null)
                return "Użyj SORT ponownie, gdy dostępne dane modów będą aktualne. Relay nie zmieni kolejności plików ani konfiguracji loadera.";
            if (dependency.Result is { } result)
            {
                if (result.Status is ModDependencyCheckStatus.Ambiguous or ModDependencyCheckStatus.Unknown)
                    return "Nie podejmuj naprawy na podstawie niepełnych danych. Użyj CHECK, aby odświeżyć ocenę; wynik nie potwierdza zgodności ani niezgodności.";
                if (result.Status == ModDependencyCheckStatus.OptionalMissing)
                    return "Brak elementu opcjonalnego nie blokuje moda. Sprawdź jego dokumentację tylko wtedy, gdy potrzebujesz opisanej funkcji.";

                if (result.Kind is ModDependencyKind.LoaderVersion or ModDependencyKind.LoaderBuild
                    || result.TargetKind == ModDependencyTargetKind.Loader)
                {
                    var loaderName = HasText(notification.TargetModName)
                        ? notification.TargetModName
                        : "wymagany loader";
                    var loaderVersion = HasText(result.RequiredVersion)
                        ? $" Wymagana wersja: {result.RequiredVersion}."
                        : string.Empty;
                    return $"Wymagany jest {loaderName}.{loaderVersion} Sprawdź wersję i wymagania moda. Jeśli Relay obsługuje ten loader dla tej gry, możesz użyć dostępnego przepływu po potwierdzeniu.";
                }

                if (result.Kind == ModDependencyKind.GameVersion)
                    return $"Mod {dependency.ModName} deklaruje wymagania dotyczące wersji gry."
                        + (HasText(result.RequiredVersion) ? $" Wymagana wersja: {result.RequiredVersion}." : string.Empty)
                        + " Sprawdź zgodność z grą wskazaną w opisie CHECK.";

                var target = HasText(notification.TargetModName)
                    ? $" „{notification.TargetModName}”"
                    : string.Empty;
                var requiredVersion = HasText(result.RequiredVersion)
                    ? $" Wymagana wersja: {result.RequiredVersion}."
                    : string.Empty;
                return result.Status switch
                {
                    ModDependencyCheckStatus.Missing =>
                        GetMissingModAction(notification, target, requiredVersion),
                    ModDependencyCheckStatus.Disabled =>
                        $"Włącz{target} z biblioteki Relay, jeśli chcesz go użyć. Aktywacja przejdzie przez SHIELD i wymagane kontrole; następnie ponów CHECK.{requiredVersion}",
                    ModDependencyCheckStatus.VersionMismatch =>
                        $"Porównaj wymaganą wersję z wykrytą i wybierz wydanie spełniające zadeklarowany warunek. Następnie ponów CHECK.{requiredVersion}",
                    ModDependencyCheckStatus.Conflict =>
                        "Sprawdź deklarację konfliktu i nazwy modów. Wyłączanie jest możliwe tylko przez ekran konfliktu i wymaga potwierdzenia.",
                    _ => "Wymaganie jest spełnione. Ponów CHECK, jeśli stan biblioteki uległ zmianie."
                };
            }
        }

        if (notification.IsVirusNotification)
            return notification.CanRestore
                ? "Nie uruchamiaj ani nie przywracaj podejrzanego pliku. PRZYWRÓĆ otwiera potwierdzenie działania w Windows; użyj go tylko po sprawdzeniu zgłoszenia Defendera."
                : "Nie uruchamiaj ani nie przywracaj podejrzanego pliku. Sprawdź szczegóły wyniku R SHIELD i zgłoszenie Microsoft Defendera.";

        if (notification.CanRecoverDeployment)
            return "Zamknij grę i użyj NAPRAW. Relay sprawdzi rejestr oraz kopię oryginału i nie zastąpi zmodyfikowanej lub nieznanej zawartości.";

        if (notification.VerificationCode == "SafeScanRecovery")
            return "Sprawdź szczegóły odzyskiwania. Nie uruchamiaj kolejnego Safe Scan ani CHECK dla tej gry, dopóki oczekujące odzyskiwanie nie zostanie rozstrzygnięte.";

        if (notification.IsInstallationFailure || notification.IsUpdateFailure)
            return notification.DefenderAction.Contains("nieukończony", StringComparison.OrdinalIgnoreCase)
                || notification.DefenderAction.Contains("nie potwierdzono", StringComparison.OrdinalIgnoreCase)
                    ? "Nie ponawiaj operacji ani nie zmieniaj wskazanych plików. Sprawdź szczegóły rollbacku i użyj dostępnej operacji odzyskiwania."
                    : "Sprawdź podaną przyczynę i stan rollbacku. Ponów operację dopiero po jej wyjaśnieniu; Relay nie naprawia ani nie nadpisuje plików automatycznie.";

        if (notification.VerificationCode is not null)
            return "Sprawdź konkretny opis oraz szczegóły techniczne. Relay nie wykonał automatycznej naprawy.";

        if (HasText(notification.OperationReason))
            return "Przejrzyj wskazaną przyczynę i rezultat operacji. Samo otwarcie lub zignorowanie powiadomienia nie zmienia plików.";

        return "Przejrzyj opis i dostępne informacje źródłowe. Samo otwarcie lub zignorowanie powiadomienia nie zmienia plików.";
    }

    private static string StatusDescription(ModDependencyCheckResult result) => result.Status switch
    {
        ModDependencyCheckStatus.Missing => "Brakuje wymaganego moda lub składnika.",
        ModDependencyCheckStatus.Disabled => "Wymagany mod jest wyłączony.",
        ModDependencyCheckStatus.VersionMismatch => "Wykryta wersja nie spełnia wymagania.",
        ModDependencyCheckStatus.OptionalMissing => "Opcjonalny składnik nie jest dostępny.",
        ModDependencyCheckStatus.Conflict => "Deklaracje wskazują na konflikt.",
        ModDependencyCheckStatus.Ambiguous => "Nie można jednoznacznie ustalić wymaganego moda.",
        ModDependencyCheckStatus.Satisfied => "Wymaganie jest spełnione.",
        _ => "Dostępne dane nie pozwalają potwierdzić wymagania."
    };

    private static string GetMissingModAction(
        RelayNotification notification,
        string target,
        string requiredVersion)
    {
        var confirmedMatch = notification.SmartDependencyMatches.FirstOrDefault(match => match.CanOpenOfficialPage)
            ?? notification.SmartDependencyMatches.FirstOrDefault(match => match.IsConfirmed);
        if (confirmedMatch is not null)
        {
            var version = HasText(confirmedMatch.RequiredVersion)
                ? confirmedMatch.RequiredVersion
                : notification.Dependency?.Result?.RequiredVersion;
            var versionText = HasText(version) ? $" Wymagana wersja: {version}." : string.Empty;
            var pageAction = confirmedMatch.CanOpenOfficialPage
                ? "Użyj OTWÓRZ STRONĘ, aby przejść do potwierdzonego źródła."
                : "Nie potwierdzono poprawnej strony tego źródła.";
            return $"Brakuje moda „{confirmedMatch.Name}” na platformie {confirmedMatch.PlatformDisplay}.{versionText} "
                + pageAction;
        }

        return $"Sprawdź dostępność wymaganego moda{target}.{requiredVersion} "
            + "Relay nie ma potwierdzonego źródła i nie zgaduje platformy ani linku.";
    }

    private static bool IsOlderMinimumVersion(ModDependencyCheckResult result) =>
        result.VersionConstraintKind == ModDependencyVersionConstraintKind.Minimum
        && Version.TryParse(result.ActualVersion, out var actual)
        && Version.TryParse(result.RequiredVersion, out var required)
        && actual < required;

    private static bool ContainsAny(string value, params string[] fragments) =>
        fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    private static bool HasText(string? value) => !string.IsNullOrWhiteSpace(value);

    private static string DisplayVersion(string? version) => HasText(version) ? version! : "nieznana";

    private static string FirstMeaningfulLine(string message) =>
        message.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .FirstOrDefault(line => line.Length > 0) ?? "Szczegóły nie są dostępne.";

    public static string FormatDiagnosticDetails(DiagnosticEvent diagnostic) =>
        string.Join(Environment.NewLine, new[]
        {
            $"Źródło: {diagnostic.Source}",
            $"Wykryto: {diagnostic.OccurredAt:g}",
            $"Rodzaj problemu: {diagnostic.Kind}",
            $"Pewność przyczyny: {diagnostic.Confidence}",
            $"Przyczyna: {diagnostic.Cause}",
            $"Konsekwencje: {diagnostic.Consequences}",
            diagnostic.ModNames.Count == 0 ? null : $"Powiązane mody: {string.Join(", ", diagnostic.ModNames)}",
            $"Możliwość odzyskania: {(diagnostic.IsRecoverable ? "dostępna według zarejestrowanych danych" : "niepotwierdzona")}",
            diagnostic.Evidence.Count == 0
                ? null
                : "Dowody:" + Environment.NewLine + string.Join(Environment.NewLine, diagnostic.Evidence.Select(evidence =>
                    $"- {evidence.Source}: {evidence.Description}"
                    + (string.IsNullOrWhiteSpace(evidence.TechnicalDetails) ? string.Empty : $" ({evidence.TechnicalDetails})"))),
            string.IsNullOrWhiteSpace(diagnostic.TechnicalDetails)
                ? null
                : $"Szczegóły techniczne: {diagnostic.TechnicalDetails}"
        }.OfType<string>());
}
