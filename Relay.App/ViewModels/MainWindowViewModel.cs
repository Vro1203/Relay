using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using System.Globalization;
using Avalonia;
using Avalonia.Threading;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Relay.App.Services;
using Relay.Core.Interfaces;
using Relay.Core.Models;
using Relay.GameProfiles;

namespace Relay.App.ViewModels;

public enum RelayPage
{
    GameLibrary,
    ModLibrary,
    Settings
}

public enum RelayModal
{
    None,
    AddGame,
    AddMod,
    EditGame,
    CreateBag,
    EditBag,
    ConfirmDeleteBag,
    ConfirmDelete,
    ConfirmDeleteMod,
    ConfirmDependentModOperation,
    LoadOrderResult,
    ConflictResolution
}

public enum RelayEngineState
{
    Idle,
    Working,
    Completed,
    Error
}

public sealed record LoadOrderDisplayMod(int Number, string Name)
{
    public string NumberLabel => Number.ToString("D2", CultureInfo.InvariantCulture);
}

public sealed record ConflictResolutionModOption(
    Guid ModId,
    string Name,
    string Version,
    bool IsRecommended,
    string Reason,
    bool IsSelected)
{
    public string VersionDisplay => string.IsNullOrWhiteSpace(Version)
        ? "Wersja nieznana"
        : $"Wersja: {Version}";
    public string ActionText => IsSelected ? "Pozostanie włączony" : "Zostanie wyłączony";
}

public sealed record RelayNotification(
    string Title,
    string Message,
    DateTimeOffset CreatedAt,
    string ModName = "",
    string Severity = "Nie podano przez Defendera",
    string DefenderAction = "Nie podano w komunikacie Defendera",
    string Reason = "Nie podano w komunikacie Defendera",
    string ThreatNames = "Nie podano nazwy zagrożenia",
    string FileName = "",
    string Sha256 = "",
    int ThreatCount = 0,
    bool CanRestore = false,
    bool IsVirusNotification = false)
{
    public Guid NotificationId { get; init; } = Guid.NewGuid();
    public bool IsRead { get; init; }
    public string? BagName { get; init; }
    public Guid? BagId { get; init; }
    public DependencyNotification? Dependency { get; init; }
    public DiagnosticEvent? Diagnostic { get; init; }
    public SmartRepairPlan? SmartRepair { get; init; }
    public ModConflictCheckFinding? Conflict { get; init; }
    public ModUpdateNotification? Update { get; init; }
    public bool IsDependencyNotification => Dependency is not null;
    public bool IsDiagnosticNotification => Diagnostic is not null;
    public bool CanApplySmartRepair => SmartRepair?.Status == SmartRepairStatus.Ready;
    public bool IsConflictNotification => Conflict is not null;
    public bool IsUpdateNotification => Update is not null;
    public bool IsAvailableUpdateNotification => Update?.Status == ModUpdateStatus.UpdateAvailable;
    public bool HasUpdatePage => IsAvailableUpdateNotification && !string.IsNullOrWhiteSpace(Update?.UpdateUrl);
    public bool IsInstallationFailure { get; init; }
    public bool IsUpdateFailure { get; init; }
    public string? GameName { get; init; }
    public string? OperationReason { get; init; }
    public string? OperationAction { get; init; }
    public IReadOnlyList<string> OperationAffectedMods { get; init; } = [];
    public string? TargetModName { get; init; }
    public string DisplayTitle => RelayNotificationContentGenerator.Create(this).Title;
    public string ListCause => RelayNotificationContentGenerator.Create(this).ListCause;
    public IReadOnlyList<SmartDependencyMatch> SmartDependencyMatches =>
        Dependency?.SmartMatches ?? [];
    public bool HasSmartDependencyMatches => SmartDependencyMatches.Count > 0;
    public bool IsSearchingDependencies => Dependency?.IsSearchingDependencies == true;
    public string UpdatePlatformDisplay => Update?.Platform switch
    {
        ConnectPlatform.NexusMods => "Nexus Mods",
        ConnectPlatform.Thunderstore => "Thunderstore",
        ConnectPlatform.ModIo => "mod.io",
        _ => "Nieznana platforma"
    };
    public string UpdatePlatformLabel => UpdatePlatformDisplay.ToUpperInvariant();
    public string UpdateInstalledVersionDisplay =>
        Update?.InstalledVersion is { } installedVersion
        && !string.IsNullOrWhiteSpace(installedVersion)
            ? installedVersion
            : "Nieznana";
    public string UpdateAvailableVersionDisplay =>
        Update?.AvailableVersion is { } availableVersion
        && !string.IsNullOrWhiteSpace(availableVersion)
            ? availableVersion
            : "Nieznana";
    public string UpdateChangelogDisplay =>
        Update?.Changelog is { } changelog && !string.IsNullOrWhiteSpace(changelog)
            ? changelog
            : "CONNECT nie udostępnił historii zmian dla tego wydania.";
    public string UpdateAuthorDisplay =>
        string.IsNullOrWhiteSpace(Update?.Author) ? "Autor niepodany" : Update.Author;
    public string UpdateCompatibilityDisplay => Update is { } update
        ? $"Gra: {CompatibilityLabel(update.GameCompatibility)} · Mod loader: {CompatibilityLabel(update.LoaderCompatibility)}"
        : string.Empty;
    public bool HasUpdateDate => Update?.AvailableAt is not null;
    public string UpdateDateDisplay => Update?.AvailableAt is { } availableAt
        ? $"Data wydania: {availableAt.LocalDateTime:g}"
        : "Data wydania nieznana";
    private static string CompatibilityLabel(ModUpdateCompatibility compatibility) => compatibility switch
    {
        ModUpdateCompatibility.Compatible => "zgodny",
        ModUpdateCompatibility.Incompatible => "niezgodny",
        _ => "niepotwierdzona"
    };
    public string ContextSummary => Dependency is { } dependency
        ? $"{dependency.GameName} · {dependency.ModName}"
        : Diagnostic is { } diagnostic
            ? $"{diagnostic.GameName} · {string.Join(", ", diagnostic.ModNames.DefaultIfEmpty("Gra lub Relay"))}"
        : Update is { } update
            ? $"{update.GameName} · {update.ModName}"
            : BagName is { Length: > 0 } bagName
                ? $"{GameName ?? "Gra"} · BAG {bagName}"
            : !string.IsNullOrWhiteSpace(GameName) && !string.IsNullOrWhiteSpace(ModName)
                ? $"{GameName} · {ModName}"
                : !string.IsNullOrWhiteSpace(GameName)
                    ? GameName
                    : string.IsNullOrWhiteSpace(ModName) ? CreatedAt.ToString("g") : ModName;
    public string WhatHappened => RelayNotificationContentGenerator.Create(this).WhatHappened;
    public string RecommendedAction => RelayNotificationContentGenerator.Create(this).RecommendedAction;
    public string UsefulInformation => string.Join(Environment.NewLine, new[]
    {
        $"Zarejestrowano: {CreatedAt:g}",
        Update is { } update
            ? $"Gra: {update.GameName}\nMod: {update.ModName}\nAutor: {update.Author ?? "Niepodany"}\nPlatforma: {update.Platform}\nZainstalowana wersja: {update.InstalledVersion}\nNajnowsza kompatybilna wersja: {update.AvailableVersion}"
                + (update.AvailableAt is { } availableAt ? $"\nData aktualizacji: {availableAt:g}" : string.Empty)
                + (update.AvailableFileId is { Length: > 0 } fileId ? $"\nIdentyfikator pliku: {fileId}" : string.Empty)
                + $"\nZgodność gry: {update.GameCompatibility}\nZgodność loadera: {update.LoaderCompatibility}"
                + (string.IsNullOrWhiteSpace(update.Changelog) ? string.Empty : $"\nHistoria zmian: {update.Changelog}")
            : null,
        Conflict is { } conflict
            ? $"Stan: {conflict.State}\nWażność: {conflict.Severity}\nWiarygodność: {conflict.Confidence}\nZasięg: {conflict.Scope}"
            : null,
        Diagnostic is { } diagnostic
            ? $"Wersja RELAY: {diagnostic.ApplicationVersion} ({diagnostic.BuildConfiguration})\nRodzaj: {diagnostic.Kind}\nPewność przyczyny: {diagnostic.Confidence}\nPrzyczyna: {diagnostic.Cause}\nKonsekwencje: {diagnostic.Consequences}"
            : null,
        Dependency is { } dependency
            ? $"Gra: {dependency.GameName}\nMod: {dependency.ModName}\nStan powiadomienia: {(dependency.IsActive ? "aktywne" : "nieaktywne")}"
            : string.IsNullOrWhiteSpace(ModName) ? null : $"Mod: {ModName}",
        TargetModName is null ? null : $"Wymagany mod: {TargetModName}",
        Dependency is { } severity ? $"Ważność: {severity.Severity switch
        {
            DependencyNotificationSeverity.High => "wysoka",
            DependencyNotificationSeverity.Medium => "średnia",
            DependencyNotificationSeverity.Low => "niska",
            _ => "nieustalona"
        }}" : null,
        Dependency?.Result?.RequiredVersion is { Length: > 0 } required ? $"Wymagana wersja: {required}" : null,
        Dependency?.Result?.ActualVersion is { Length: > 0 } actual ? $"Wykryta wersja: {actual}" : null,
        Dependency?.LoadOrderIssue is { } order && order.ModNames.Count > 0
            ? $"Powiązane mody: {string.Join(", ", order.ModNames)}" : null,
        IsInstallationFailure || IsUpdateFailure ? $"Stan przywracania plików: {DefenderAction}" : null,
        IsInstallationFailure || IsUpdateFailure ? $"Przyczyna zgłoszona przez Relay: {Reason}" : null,
        GameName is null ? null : $"Gra: {GameName}",
        OperationReason is null ? null : $"Przyczyna operacji: {OperationReason}",
        OperationAction is null ? null : $"Czynność Relay: {OperationAction}",
        OperationAffectedMods.Count == 0 ? null
            : $"Mody objęte operacją: {string.Join(", ", OperationAffectedMods)}",
        IsVirusNotification ? $"Poziom zagrożenia podany przez Defendera: {Severity}" : null,
        IsVirusNotification ? $"Rozpoznane zagrożenia: {ThreatNames}" : null,
        IsVirusNotification ? $"Działanie Defendera: {DefenderAction}" : null,
        IsVirusNotification ? $"Powód podany przez Defendera: {Reason}" : null,
        IsVirusNotification && CanRestore ? "Defender zgłosił przeniesienie do kwarantanny. Przywracanie jest ryzykowne." : null,
        IsVirusNotification && !string.IsNullOrWhiteSpace(FileName) ? $"Plik: {FileName}" : null,
        "Przeczytanie lub zignorowanie powiadomienia nie naprawia problemu i nie zmienia plików."
    }.OfType<string>());
    public string DiagnosticDetails => Diagnostic is { } diagnostic
        ? RelayNotificationContentGenerator.FormatDiagnosticDetails(diagnostic)
        : Update is { } update
        ? string.Join(Environment.NewLine, new[]
        {
            $"Źródło: CONNECT / {update.Platform}.",
            $"Stan: {update.Status}.",
            $"Identyfikator moda Relay: {update.ModId:D}",
            $"Identyfikator gry Relay: {update.GameId:D}",
            string.IsNullOrWhiteSpace(update.AvailableFileId) ? null : $"Identyfikator pliku źródłowego: {update.AvailableFileId}",
            string.IsNullOrWhiteSpace(update.UpdateUrl) ? null : $"Strona źródłowa: {update.UpdateUrl}",
            update.FirstSeenAt == default ? null : $"Pierwsze wykrycie: {update.FirstSeenAt:g}",
            $"Ostatnia weryfikacja: {update.UpdatedAt:g}",
            string.IsNullOrWhiteSpace(update.Diagnostic) ? null : $"Diagnostyka: {update.Diagnostic}"
        }.OfType<string>())
        : Dependency is not null
        ? DependencyDetails
        : string.Join(Environment.NewLine, new[]
        {
            IsVirusNotification ? "Źródło: zgłoszenie SHIELD / Microsoft Defender."
                : VerificationCode == "SafeScanRecovery" ? "Źródło: odzyskiwanie Safe Scan."
                : VerificationCode is not null ? "Źródło: weryfikacja Relay."
                : "Źródło: zgłoszenie aplikacji Relay.",
            string.IsNullOrWhiteSpace(VerificationCode) ? null : $"Kod weryfikacji: {VerificationCode}",
            VerificationGameId is null ? null : $"Identyfikator Relay gry: {VerificationGameId:D}",
            VerificationModId is null ? null : $"Identyfikator Relay moda: {VerificationModId:D}",
            string.IsNullOrWhiteSpace(VerificationPath) ? null : $"Ścieżka weryfikacji: {VerificationPath}",
            IsInstallationFailure ? $"Mod: {ModName}" : null,
            IsVirusNotification ? $"Treść zgłoszenia: {Message}" : null,
            IsVirusNotification || IsInstallationFailure || IsUpdateFailure
                ? $"Uzasadnienie z raportu: {Reason}" : null,
            IsVirusNotification ? $"Liczba zagrożeń z raportu: {ThreatCount}" : null,
            string.IsNullOrWhiteSpace(Sha256) ? null : $"SHA-256: {Sha256}",
            !IsVirusNotification && !string.IsNullOrWhiteSpace(Reason)
                && Reason != "Nie podano w komunikacie Defendera" ? $"Diagnostyka: {Reason}" : null
        }.OfType<string>());
    public string DependencyDetails
    {
        get
        {
            if (Dependency?.LoadOrderIssue is { } issue)
            {
                return string.Join(Environment.NewLine, new[]
                {
                    "Źródło: przewidywana kolejność Relay i graf deklaracji; nie jest to odczyt rzeczywistej kolejności loadera.",
                    $"Rodzaj problemu: {DescribeLoadOrderIssue(issue.Kind)}",
                    issue.ModNames.Count == 0 ? null : $"Powiązane mody: {string.Join(", ", issue.ModNames)}",
                    string.IsNullOrWhiteSpace(issue.Reason) ? null : $"Przyczyna: {issue.Reason}",
                    string.IsNullOrWhiteSpace(issue.Action) ? null : $"Co zrobić: {issue.Action}"
                }.OfType<string>());
            }

            if (Dependency?.Result is not { } result)
                return string.Empty;
            return string.Join(Environment.NewLine, new[]
            {
                "Źródło oceny: DEPENDENCY CHECK i graf deklaracji.",
                $"Rodzaj: {DescribeDependencyKind(result.Kind)}",
                $"Typ celu: {DescribeDependencyTarget(result.TargetKind)}",
                string.IsNullOrWhiteSpace(result.TargetIdentifier) ? null : $"Identyfikator: {result.TargetIdentifier}",
                result.TargetModId is null ? null : $"Identyfikator Relay celu: {result.TargetModId:D}",
                $"Mod deklarujący Relay: {result.DeclaringModId:D}",
                result.RequiredVersion is null ? null : $"Wymagana wersja: {result.RequiredVersion}",
                result.VersionConstraintKind == ModDependencyVersionConstraintKind.Unknown
                    ? null : $"Rodzaj ograniczenia: {DescribeVersionConstraint(result.VersionConstraintKind)}",
                result.ActualVersion is null ? null : $"Wykryta wersja: {result.ActualVersion}",
                $"Status: {DescribeDependencyStatus(result.Status)}",
                string.IsNullOrWhiteSpace(result.Reason) ? null : $"Uzasadnienie CHECK: {result.Reason}",
                string.IsNullOrWhiteSpace(result.Source) ? null : $"Źródło: {result.Source}",
                string.IsNullOrWhiteSpace(result.RawDeclaration) ? null : $"Deklaracja: {result.RawDeclaration}",
                $"Wiarygodność: {DescribeConfidence(result.Confidence)}",
                $"Analiza: {DescribeAnalysisStatus(result.AnalysisStatus)}",
                result.Depth == 0 ? null : $"Głębokość: {result.Depth}",
                string.IsNullOrWhiteSpace(result.SourceContentSha256) ? null : $"SHA-256 źródła: {result.SourceContentSha256}",
                result.AnalyzedAt is null ? null : $"Data analizy: {result.AnalyzedAt.Value.ToString("g")}"
            }.OfType<string>().Concat((Dependency?.Results ?? [])
                .Where(other => other != result)
                .Select(other => $"{other.TargetIdentifier ?? DescribeDependencyTarget(other.TargetKind)}: "
                    + $"{DescribeDependencyStatus(other.Status)}; wymagana wersja: {other.RequiredVersion ?? "nieznana"}; "
                    + $"źródło: {other.Source}; deklaracja: {other.RawDeclaration}")));
        }
    }

    private static string DescribeDependencyKind(ModDependencyKind kind) => kind switch
    {
        ModDependencyKind.Required => "Wymagana zależność",
        ModDependencyKind.Optional => "Opcjonalna zależność",
        ModDependencyKind.LoadBefore => "Załaduj przed",
        ModDependencyKind.LoadAfter => "Załaduj po",
        ModDependencyKind.Incompatible => "Niezgodność",
        ModDependencyKind.GameVersion => "Wymagana wersja gry",
        ModDependencyKind.LoaderVersion => "Wymagana wersja loadera",
        ModDependencyKind.Analysis => "Analiza zależności",
        ModDependencyKind.GameProcess => "Wymagany proces gry",
        ModDependencyKind.LoaderBuild => "Wymagana kompilacja loadera",
        ModDependencyKind.LoadPriority => "Priorytet ładowania",
        _ => "Wymaganie środowiska"
    };

    private static string DescribeDependencyTarget(ModDependencyTargetKind kind) => kind switch
    {
        ModDependencyTargetKind.Mod => "mod",
        ModDependencyTargetKind.Package => "pakiet",
        ModDependencyTargetKind.Assembly => "biblioteka DLL",
        ModDependencyTargetKind.Library => "biblioteka",
        ModDependencyTargetKind.Loader => "loader",
        ModDependencyTargetKind.Game => "gra",
        ModDependencyTargetKind.Process => "proces gry",
        ModDependencyTargetKind.Runtime => "środowisko uruchomieniowe",
        _ => "platforma"
    };

    internal static string DescribeDependencyStatus(ModDependencyCheckStatus status) => status switch
    {
        ModDependencyCheckStatus.Satisfied => "Spełniona",
        ModDependencyCheckStatus.Missing => "Brak",
        ModDependencyCheckStatus.Disabled => "Wyłączona",
        ModDependencyCheckStatus.VersionMismatch => "Niezgodna wersja",
        ModDependencyCheckStatus.OptionalMissing => "Opcjonalna — niedostępna",
        ModDependencyCheckStatus.Ambiguous => "Niejednoznaczna",
        ModDependencyCheckStatus.Conflict => "Konflikt",
        _ => "Nie można potwierdzić"
    };

    internal static string DescribeAnalysisStatus(ModDependencyAnalysisStatus status) => status switch
    {
        ModDependencyAnalysisStatus.NotAnalyzed => "Nie przeanalizowano",
        ModDependencyAnalysisStatus.Analyzing => "Analiza w toku",
        ModDependencyAnalysisStatus.NoDependencies => "Nie wykryto deklarowanych zależności",
        ModDependencyAnalysisStatus.Succeeded => "Zakończona",
        ModDependencyAnalysisStatus.Partial => "Częściowa",
        ModDependencyAnalysisStatus.Failed or ModDependencyAnalysisStatus.AnalysisFailed => "Błąd analizy",
        ModDependencyAnalysisStatus.ManifestNotFound => "Nie znaleziono manifestu",
        ModDependencyAnalysisStatus.Ambiguous => "Niejednoznaczna",
        _ => "Nieznana"
    };

    private static string DescribeVersionConstraint(ModDependencyVersionConstraintKind kind) => kind switch
    {
        ModDependencyVersionConstraintKind.Minimum => "Minimalna",
        ModDependencyVersionConstraintKind.Exact => "Dokładna",
        ModDependencyVersionConstraintKind.Range => "Zakres",
        _ => "Nieznana"
    };

    private static string DescribeConfidence(ModIdentityConfidence confidence) => confidence switch
    {
        ModIdentityConfidence.Confirmed => "Potwierdzona",
        ModIdentityConfidence.Inferred => "Wywnioskowana",
        _ => "Nieznana"
    };
    private static string DescribeLoadOrderIssue(ModLoadOrderIssueKind kind) => kind switch
    {
        ModLoadOrderIssueKind.DependencyCycle => "Cykl zależności",
        ModLoadOrderIssueKind.ConflictingRequirements => "Sprzeczne reguły kolejności",
        ModLoadOrderIssueKind.InvalidOrder => "Niespełnione wymaganie kolejności",
        _ => "Brak danych do weryfikacji"
    };
    public Guid? VerificationGameId { get; init; }
    public Guid? VerificationModId { get; init; }
    public string? VerificationCode { get; init; }
    public string? VerificationPath { get; init; }
    public bool CanRecoverDeployment =>
        VerificationCode is "OrphanDeploymentRegistryEntry"
            or "DisabledModInRegistry"
            or "DisabledModStillDeployed"
        && VerificationGameId is not null
        && VerificationModId is not null
        && !string.IsNullOrWhiteSpace(VerificationPath);
}

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly HashSet<string> _hiddenNotificationKeys = new(StringComparer.Ordinal);

    public const double ExpandedModLibraryHeaderHeight = 249;
    private const double CollapsedModLibraryHeaderHeight = 40;
    private const double ModLibraryHeaderTopMargin = 155;

    private enum DependentModOperation
    {
        None,
        Disable,
        Delete,
        Restart
    }

    private static bool _isAvaloniaUiAvailable;

    public static void EnableAvaloniaUiDispatcher() =>
        _isAvaloniaUiAvailable = true;

    public static void DisableAvaloniaUiDispatcher() =>
        _isAvaloniaUiAvailable = false;
    private const int MaximumCatalogPreviewBytes = 1024 * 1024;
    private static readonly HttpClient CatalogImageClient = new() { Timeout = TimeSpan.FromSeconds(5) };
    private static readonly string[] GamePlatforms =
        ["Steam", "Epic Games", "GOG", "Xbox", "Microsoft Store", "Inna / ręczna", "Nieznana"];
    private static readonly string[] SettingsCategories =
    [
        "Wygląd", "Animacje", "Język", "Zarządzanie plikami", "Bezpieczeństwo", "Informacje"
    ];

    private readonly IFilePickerService _filePicker;
    private readonly IAppSettingsStore _settingsStore;
    private readonly IGameRepository _gameRepository;
    private readonly IGameCatalog _gameCatalog;
    private readonly IGameDetectionService _gameDetectionService;
    private readonly IGameIconService _gameIcons;
    private readonly IGameArtworkService? _gameArtwork;
    private readonly IGameFolderOpener _folderOpener;
    private readonly IGameEngineDetector? _engineDetector;
    private readonly IModRepository? _modRepository;
    private readonly IModLibraryService? _modLibraryService;
    private readonly IModDependencyCheckService? _modDependencyCheckService;
    private readonly IModDependencyGraphService? _modDependencyGraphService;
    private readonly IModLoadOrderService? _modLoadOrderService;
    private readonly IModCompatibilityService? _modCompatibilityService;
    private readonly IDependencyNotificationService? _dependencyNotifications;
    private readonly IDiagnosticsService? _diagnostics;
    private readonly ISmartRepairService? _smartRepair;
    private readonly IModConflictCheckService? _modConflictCheckService;
    private readonly IBagService? _bagService;
    private readonly IConnectService? _connectService;
    private readonly IModUpdateDetectionService? _modUpdateDetection;
    private readonly IModUpdateApplyService? _modUpdateApplyService;
    private readonly IBackgroundTaskRunner? _backgroundTaskRunner;
    private readonly SemaphoreSlim _dependencyNotificationRefreshLock = new(1, 1);
    private readonly SemaphoreSlim _modUpdateNotificationRefreshLock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, byte> _modUpdateChecksScheduledGames = new();
    private readonly ConcurrentDictionary<Guid, byte> _modUpdateChecksScheduledMods = new();
    private readonly IModWarehouseService? _modWarehouse;
    private readonly IRelayShieldService? _relayShield;
    private readonly ISafeScanService? _safeScan;
    private readonly IModShieldResults? _modShieldResults;
    private readonly IModLoaderService? _modLoaderService;
    private readonly IRunningGameDetector? _runningGameDetector;
    private readonly IGameBackupService? _gameBackups;
    private readonly IBackgroundVerificationService? _backgroundVerification;
    private readonly IGameOperationState? _gameOperations;
    private bool _isStartupRecoveryComplete = true;
    private string _startupRecoveryStatus = string.Empty;
    private readonly IAppDataPaths _appDataPaths;
    private readonly IOperationLogger _logger;
    private readonly IErrorHandler _errorHandler;
    private readonly TimeSpan _demoTickInterval;
    private readonly TimeSpan _completionDisplayDuration;
    private readonly TimeSpan _idleReturnDelay;
    private readonly List<UiSnapshot> _history = [];
    private readonly List<ModCardViewModel> _allModCards = [];
    private DependentModOperation _pendingDependentModOperation;
    private Guid[] _pendingDependentModIds = [];
    private readonly List<string> _pendingModArchivePaths = [];
    private ModLoaderInstallPlan? _pendingLoaderPlan;
    private Game? _pendingLoaderGame;
    private ModCardViewModel? _pendingLoaderModCard;
    private IReadOnlyList<string> _pendingLoaderExistingFiles = [];
    private CancellationTokenSource? _loaderInstallCancellation;
    private DispatcherTimer? _runningGameTimer;
    private RunningGameCheck? _runningGameCheck;
    private FileSystemWatcher? _modScanWatcher;
    private readonly Dictionary<string, FileSystemWatcher> _externalModScanWatchers = new(StringComparer.OrdinalIgnoreCase);
    private long _modScanRefreshVersion;
    private readonly object _modScanRefreshLock = new();
    private CancellationTokenSource? _modScanRefreshCancellation;
    private bool _modScanMonitoringFailed;
    private Guid? _safeScanGameId;
    private readonly Dictionary<string, byte[]> _catalogPreviewImageCache = new(StringComparer.Ordinal);
    private int _historyIndex;
    private CancellationTokenSource? _engineCancellation;
    private CancellationTokenSource? _backgroundVerificationCancellation;
    private readonly object _dependencyLookupSync = new();
    private readonly Dictionary<Guid, CancellationTokenSource> _dependencyLookups = [];
    private volatile bool _isBackgroundVerificationStopped;
    private readonly ConcurrentDictionary<string, byte> _backgroundVerificationNotificationKeys =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _dependencyCheckNotificationKeys =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, byte> _installRecoveryNotificationKeys = new();
    private readonly ConcurrentDictionary<Guid, ModCompatibilityRecord> _compatibilityRecords = new();
    private readonly ConcurrentDictionary<string, SmartRepairPlan> _smartRepairPlans = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, byte> _connectDetectionScheduledGames = new();
    private readonly ConcurrentDictionary<Guid, byte> _connectDetectionScheduledMods = new();
    private readonly ConcurrentDictionary<Guid, (Guid GameId, DateTimeOffset RetryAfter)> _connectDetectionRetryQueue = new();
    private int _compatibilityPulseVersion;
    [ObservableProperty]
    private bool _isSafeScanRunning;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VirusScanRingBrush))]
    [NotifyPropertyChangedFor(nameof(VirusScanProgressText))]
    private int _virusScanProgress;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VirusScanRingBrush))]
    [NotifyPropertyChangedFor(nameof(VirusScanProgressText))]
    private bool _hasVirusScanData;
    [ObservableProperty]
    private string _virusScanStatus = "BRAK DANYCH";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CompatibilityRingValue))]
    [NotifyPropertyChangedFor(nameof(CompatibilityProgressText))]
    private int _compatibilityVerificationProgress;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCompatibilityDataOrProgress))]
    [NotifyPropertyChangedFor(nameof(CompatibilityRingValue))]
    [NotifyPropertyChangedFor(nameof(CompatibilityProgressText))]
    [NotifyPropertyChangedFor(nameof(CompatibilityStatusDisplay))]
    [NotifyPropertyChangedFor(nameof(CompatibilityRingColor))]
    [NotifyPropertyChangedFor(nameof(CompatibilityRingBrush))]
    [NotifyPropertyChangedFor(nameof(CompatibilityAutomationName))]
    private bool _isCompatibilityVerifying;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCompatibilityDataOrProgress))]
    [NotifyPropertyChangedFor(nameof(CompatibilityProgressText))]
    [NotifyPropertyChangedFor(nameof(CompatibilityAutomationName))]
    private bool _hasCompatibilityData;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CompatibilityRingValue))]
    [NotifyPropertyChangedFor(nameof(CompatibilityProgressText))]
    [NotifyPropertyChangedFor(nameof(CompatibilityAutomationName))]
    private int _modCompatibilityPercent;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CompatibilityRingColor))]
    [NotifyPropertyChangedFor(nameof(CompatibilityRingBrush))]
    [NotifyPropertyChangedFor(nameof(CompatibilityAutomationName))]
    private string _modCompatibilityColorHex = "#4D5A66";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CompatibilityStatusDisplay))]
    [NotifyPropertyChangedFor(nameof(CompatibilityAutomationName))]
    private string _modCompatibilityStatus = "BRAK DANYCH";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CompatibilityAlertGlowOpacity))]
    private bool _isCompatibilitySeverePulse;
    private CancellationTokenSource? _pathDetectionCancellation;
    private CancellationTokenSource? _catalogCancellation;
    private CancellationToken _bannerCancellationToken;
    private bool _hasBannerHost;
    private CancellationTokenSource? _artworkCancellation;
    private bool _isChangingUiState;
    private bool _isApplyingDetection;
    private bool _manualIconSelected;
    private bool _manualGameFieldsChanged;
    private string? _sourceAppId;
    private Guid _draftId;
    private Guid? _editingGameId;
    private Guid? _optionsGameId;
    private Bitmap? _gameIconPreview;
    private bool _gameIconPreviewLoaded;
    private string? _engineTitleOverride;
    private string? _engineDescriptionOverride;
    private CatalogGame? _matchedCatalogGame;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLibraryVisible))]
    [NotifyPropertyChangedFor(nameof(IsModLibraryVisible))]
    [NotifyPropertyChangedFor(nameof(IsSettingsVisible))]
    private RelayPage _currentPage = RelayPage.GameLibrary;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModLibraryHeaderHeight))]
    [NotifyPropertyChangedFor(nameof(ModLibraryHeaderTranslation))]
    [NotifyPropertyChangedFor(nameof(ModLibraryHeaderOpacity))]
    [NotifyPropertyChangedFor(nameof(IsModLibraryHeaderCollapsed))]
    [NotifyPropertyChangedFor(nameof(GameArtworkOpacity))]
    private Vector _modLibraryScrollOffset;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAddGameModalOpen))]
    [NotifyPropertyChangedFor(nameof(IsAddModModalOpen))]
    [NotifyPropertyChangedFor(nameof(IsEditGameModalOpen))]
    [NotifyPropertyChangedFor(nameof(IsCreateBagModalOpen))]
    [NotifyPropertyChangedFor(nameof(IsEditBagModalOpen))]
    [NotifyPropertyChangedFor(nameof(IsBagModalOpen))]
    [NotifyPropertyChangedFor(nameof(BagModalTitle))]
    [NotifyPropertyChangedFor(nameof(BagModalActionText))]
    [NotifyPropertyChangedFor(nameof(IsDeleteBagConfirmationOpen))]
    [NotifyPropertyChangedFor(nameof(IsDeleteConfirmationOpen))]
    [NotifyPropertyChangedFor(nameof(IsDeleteModConfirmationOpen))]
    [NotifyPropertyChangedFor(nameof(IsLoadOrderModalOpen))]
    [NotifyPropertyChangedFor(nameof(IsConflictResolutionModalOpen))]
    [NotifyPropertyChangedFor(nameof(LoadOrderDialogOpacity))]
    [NotifyPropertyChangedFor(nameof(GameModalTitle))]
    [NotifyPropertyChangedFor(nameof(GameSaveButtonText))]
    [NotifyPropertyChangedFor(nameof(IsAnyModalOpen))]
    [NotifyPropertyChangedFor(nameof(IsOverlayHitTestVisible))]
    [NotifyPropertyChangedFor(nameof(BackdropBlurRadius))]
    [NotifyPropertyChangedFor(nameof(AmbientBlurRadius))]
    [NotifyPropertyChangedFor(nameof(ModalOverlayOpacity))]
    private RelayModal _currentModal;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAnyModalOpen))]
    [NotifyPropertyChangedFor(nameof(IsOverlayHitTestVisible))]
    [NotifyPropertyChangedFor(nameof(BackdropBlurRadius))]
    [NotifyPropertyChangedFor(nameof(AmbientBlurRadius))]
    [NotifyPropertyChangedFor(nameof(ModalOverlayOpacity))]
    private bool _isLoaderConfirmationOpen;

    [ObservableProperty]
    private string _loaderConfirmationTitle = string.Empty;

    [ObservableProperty]
    private string _loaderConfirmationMessage = string.Empty;

    [ObservableProperty]
    private string _loaderExistingFilesText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoaderConfirmationActionText))]
    private bool _isLoaderReplacementConfirmation;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoaderConfirmationActionText))]
    private bool _isLoaderConfirmationError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoaderConfirmationCancelText))]
    private bool _isLoaderInstallationInProgress;

    [ObservableProperty]
    private bool _isLoaderPreparing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AmbientBlurRadius))]
    [NotifyPropertyChangedFor(nameof(LibraryMenuBlurRadius))]
    private bool _isNotificationsOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAppearanceCategory))]
    [NotifyPropertyChangedFor(nameof(IsAnimationCategory))]
    [NotifyPropertyChangedFor(nameof(IsLanguageCategory))]
    [NotifyPropertyChangedFor(nameof(IsFileManagementCategory))]
    [NotifyPropertyChangedFor(nameof(IsSecurityCategory))]
    [NotifyPropertyChangedFor(nameof(IsInformationCategory))]
    private string _selectedSettingsCategory = "Wygląd";

    [ObservableProperty]
    private bool _isPlatformDropdownOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NaviPanelHeight))]
    [NotifyPropertyChangedFor(nameof(NaviBackdropBlurRadius))]
    [NotifyPropertyChangedFor(nameof(AmbientBlurRadius))]
    [NotifyPropertyChangedFor(nameof(NaviOverlayOpacity))]
    private bool _isNaviExpanded;

    [ObservableProperty]
    private string _gameName = string.Empty;

    [ObservableProperty]
    private CatalogSuggestionViewModel? _selectedCatalogSuggestion;

    [ObservableProperty]
    private bool _isCatalogLoading;

    [ObservableProperty]
    private string _catalogStatus = string.Empty;

    [ObservableProperty]
    private string _gameInstallPath = string.Empty;

    [ObservableProperty]
    private string _gamePlatform = "Steam";

    [ObservableProperty]
    private string _gameExecutablePath = string.Empty;

    [ObservableProperty]
    private string _gameVersion = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGameIconPreview))]
    [NotifyPropertyChangedFor(nameof(GameIconPreview))]
    private string? _gameIconPath;

    [ObservableProperty]
    private string _gameDetectionStatus = string.Empty;

    [ObservableProperty]
    private bool _isGamePathValid;

    [ObservableProperty]
    private bool _isDetectingGame;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAddGameValidationMessage))]
    private string _addGameValidationMessage = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheckLoadOrder))]
    private GameCardViewModel? _selectedGame;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheckLoadOrder))]
    private bool _isLoadOrderCheckRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLoadOrderNotRequired))]
    [NotifyPropertyChangedFor(nameof(IsLoadOrderWarningVisible))]
    private string _loadOrderResultTitle = string.Empty;

    [ObservableProperty]
    private string _loadOrderResultLabel = string.Empty;

    [ObservableProperty]
    private string _loadOrderResultMessage = string.Empty;

    [ObservableProperty]
    private string _loadOrderResultNotice = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GameArtworkOpacity))]
    private Bitmap? _gameArtworkImage;
    [ObservableProperty]
    private ModCardViewModel? _selectedModCard;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LibraryMenuBlurRadius))]
    [NotifyPropertyChangedFor(nameof(LibraryMenuOpacity))]
    [NotifyPropertyChangedFor(nameof(AmbientBlurRadius))]
    private bool _isModOptionsOpen;
    [ObservableProperty]
    private bool _isRestartModConfirmation;

    [ObservableProperty]
    private bool _isDropTargetActive;

    [ObservableProperty]
    private bool _isEngineHovered;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EngineBrush))]
    [NotifyPropertyChangedFor(nameof(EngineStateLabel))]
    [NotifyPropertyChangedFor(nameof(EngineTitle))]
    [NotifyPropertyChangedFor(nameof(EngineDescription))]
    [NotifyPropertyChangedFor(nameof(IsEngineCompleted))]
    [NotifyPropertyChangedFor(nameof(IsEngineError))]
    [NotifyPropertyChangedFor(nameof(IsEngineIdle))]
    [NotifyPropertyChangedFor(nameof(IsEngineProgressVisible))]
    [NotifyPropertyChangedFor(nameof(IsEngineStateLabelVisible))]
    [NotifyPropertyChangedFor(nameof(FinishFlashOpacity))]
    [NotifyPropertyChangedFor(nameof(EngineHaloOpacity))]
    [NotifyPropertyChangedFor(nameof(EngineHaloFillOpacity))]
    [NotifyPropertyChangedFor(nameof(EngineHoloOpacity))]
    private RelayEngineState _engineState;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EngineProgressLabel))]
    [NotifyPropertyChangedFor(nameof(EngineProgressAngle))]
    [NotifyPropertyChangedFor(nameof(EngineHoloOpacity))]
    private int _engineProgress;

    [ObservableProperty]
    private double _checkRevealProgress;

    [ObservableProperty]
    private RelayNotification? _latestNotification;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsThreatDetailsVisible))]
    [NotifyPropertyChangedFor(nameof(IsAvailableUpdateSelected))]
    [NotifyPropertyChangedFor(nameof(HasSelectedUpdatePage))]
    [NotifyPropertyChangedFor(nameof(IsRegularNotificationSelected))]
    [NotifyPropertyChangedFor(nameof(CanActivateRequiredDependencyMod))]
    [NotifyPropertyChangedFor(nameof(CanApplySelectedModUpdate))]
    [NotifyPropertyChangedFor(nameof(IsSelectedUpdateIncompatible))]
    [NotifyPropertyChangedFor(nameof(UpdateApplyButtonText))]
    [NotifyPropertyChangedFor(nameof(NotificationPopupWidth))]
    private RelayNotification? _selectedNotification;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanApplySelectedModUpdate))]
    [NotifyPropertyChangedFor(nameof(UpdateApplyButtonText))]
    [NotifyPropertyChangedFor(nameof(IsUpdateApplyResultMessageVisible))]
    private bool _isModUpdateApplying;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUpdateApplyMessageVisible))]
    [NotifyPropertyChangedFor(nameof(IsUpdateApplyResultMessageVisible))]
    private string _updateApplyMessage = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUpdateApplyProgressIndeterminate))]
    private double _updateApplyProgress;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUpdateApplyProgressIndeterminate))]
    private bool _hasUpdateApplyProgress;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdateShieldStatusText))]
    [NotifyPropertyChangedFor(nameof(IsUpdateShieldWaiting))]
    [NotifyPropertyChangedFor(nameof(IsUpdateShieldVerifying))]
    [NotifyPropertyChangedFor(nameof(IsUpdateShieldVerified))]
    [NotifyPropertyChangedFor(nameof(IsUpdateShieldThreatDetected))]
    [NotifyPropertyChangedFor(nameof(IsUpdateShieldFailed))]
    private ModUpdateShieldStatus _updateShieldStatus = ModUpdateShieldStatus.Waiting;

    [ObservableProperty]
    private string _conflictResolutionReason = string.Empty;

    [ObservableProperty]
    private string _conflictResolutionRecommendationReason = string.Empty;

    [ObservableProperty]
    private Guid _selectedConflictKeepModId;

    [ObservableProperty]
    private bool _isApplyingConflictResolution;

    [ObservableProperty]
    private string _conflictResolutionPrompt =
        "Wybierz mod, który pozostanie aktywny:";

    [ObservableProperty]
    private bool _isDependencyDetailsExpanded;
    [ObservableProperty]
    private bool _isDependencyOperationConfirmation;
    [ObservableProperty]
    private string _dependentModsText = string.Empty;
    [ObservableProperty]
    private string _dependentActionButtonText = "Potwierdź";
    [ObservableProperty]
    private string _dependentOperationTitle = "Potwierdź operację";
    [ObservableProperty]
    private string _dependentOperationMessage = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModalOverlayOpacity))]
    [NotifyPropertyChangedFor(nameof(IsOverlayHitTestVisible))]
    private bool _isRestoreConfirmationOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModalOverlayOpacity))]
    [NotifyPropertyChangedFor(nameof(IsOverlayHitTestVisible))]
    private bool _isDeploymentRecoveryConfirmationOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FinishFlashOpacity))]
    [NotifyPropertyChangedFor(nameof(EngineHaloOpacity))]
    [NotifyPropertyChangedFor(nameof(EngineHaloFillOpacity))]
    private bool _isFinishFlashVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDynamicPushDisabled))]
    private bool _dynamicPushEnabled = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EngineWidgetSize))]
    [NotifyPropertyChangedFor(nameof(EngineHaloOpacity))]
    [NotifyPropertyChangedFor(nameof(EngineHaloFillOpacity))]
    [NotifyPropertyChangedFor(nameof(EngineHoloOpacity))]
    private bool _dynamicHaloEnabled = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSoftShadowDisabled))]
    private bool _softShadowEnabled = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAnimationsDisabled))]
    private bool _animationsEnabled = true;

    [ObservableProperty]
    private string _language = "pl-PL";

    [ObservableProperty]
    private string _dropPreviewMessage = "ZIP · RAR · 7Z · pliki · foldery";

    [ObservableProperty]
    private string _modSearchText = string.Empty;
    [ObservableProperty]
    private string _modTargetPath = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BagEnabledCount))]
    [NotifyPropertyChangedFor(nameof(BagDisabledCount))]
    [NotifyPropertyChangedFor(nameof(BagModalTitle))]
    [NotifyPropertyChangedFor(nameof(BagModalActionText))]
    private string _bagName = string.Empty;
    [ObservableProperty]
    private BagCardViewModel? _selectedBag;
    [ObservableProperty]
    private Guid? _editingBagId;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBagValidationMessage))]
    private string _bagValidationMessage = string.Empty;
    [ObservableProperty]
    private bool _isBagSwitchRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFileManagementError))]
    private string _fileManagementError = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConflictResolutionStatusMessage))]
    private string _conflictResolutionStatusMessage = string.Empty;

    public MainWindowViewModel(
        IFilePickerService filePicker,
        IAppSettingsStore settingsStore,
        IGameRepository gameRepository,
        IGameCatalog gameCatalog,
        IGameDetectionService gameDetectionService,
        IGameIconService gameIcons,
        IGameFolderOpener folderOpener,
        IAppDataPaths appDataPaths,
        IOperationLogger logger,
        IErrorHandler errorHandler,
        TimeSpan? demoTickInterval = null,
        TimeSpan? completionDisplayDuration = null,
        TimeSpan? idleReturnDelay = null,
        IGameEngineDetector? engineDetector = null,
        IModRepository? modRepository = null,
        IModLibraryService? modLibraryService = null,
        IModWarehouseService? modWarehouse = null,
        IGameArtworkService? gameArtwork = null,
        IRelayShieldService? relayShield = null,
        ISafeScanService? safeScan = null,
        IModShieldResults? modShieldResults = null,
        IRunningGameDetector? runningGameDetector = null,
        IGameBackupService? gameBackups = null,
        IBackgroundVerificationService? backgroundVerification = null,
        IModLoaderService? modLoaderService = null,
        IModDependencyCheckService? modDependencyCheckService = null,
        IGameOperationState? gameOperations = null,
        IDependencyNotificationService? dependencyNotifications = null,
        IModDependencyGraphService? modDependencyGraphService = null,
        IModLoadOrderService? modLoadOrderService = null,
        IModCompatibilityService? modCompatibilityService = null,
        IModConflictCheckService? modConflictCheckService = null,
        IBagService? bagService = null,
        IConnectService? connectService = null,
        IBackgroundTaskRunner? backgroundTaskRunner = null,
        IModUpdateDetectionService? modUpdateDetection = null,
        IModUpdateApplyService? modUpdateApplyService = null,
        IDiagnosticsService? diagnostics = null,
        ISmartRepairService? smartRepair = null)
    {
        _filePicker = filePicker;
        _settingsStore = settingsStore;
        _gameRepository = gameRepository;
        _gameCatalog = gameCatalog;
        _gameDetectionService = gameDetectionService;
        _gameIcons = gameIcons;
        _gameArtwork = gameArtwork;
        _folderOpener = folderOpener;
        _engineDetector = engineDetector;
        _modRepository = modRepository;
        _modLibraryService = modLibraryService;
        _modDependencyCheckService = modDependencyCheckService;
        _modDependencyGraphService = modDependencyGraphService;
        _modLoadOrderService = modLoadOrderService;
        _modCompatibilityService = modCompatibilityService;
        _modConflictCheckService = modConflictCheckService;
        _bagService = bagService;
        _connectService = connectService;
        _modUpdateDetection = modUpdateDetection;
        _modUpdateApplyService = modUpdateApplyService;
        _backgroundTaskRunner = backgroundTaskRunner;
        _dependencyNotifications = dependencyNotifications;
        _diagnostics = diagnostics;
        _smartRepair = smartRepair;
        _modWarehouse = modWarehouse;
        _relayShield = relayShield;
        _safeScan = safeScan;
        _modShieldResults = modShieldResults;
        _modLoaderService = modLoaderService;
        _runningGameDetector = runningGameDetector;
        _gameBackups = gameBackups;
        _backgroundVerification = backgroundVerification;
        _gameOperations = gameOperations;
        if (_relayShield is not null)
            _relayShield.ProgressChanged += OnRelayShieldProgressChanged;
        if (_safeScan is not null)
            _safeScan.ProgressChanged += OnSafeScanProgressChanged;
        _appDataPaths = appDataPaths;
        _logger = logger;
        _errorHandler = errorHandler;
        _demoTickInterval = demoTickInterval ?? TimeSpan.FromMilliseconds(10);
        _completionDisplayDuration = completionDisplayDuration ?? TimeSpan.FromMilliseconds(1_200);
        _idleReturnDelay = idleReturnDelay ?? TimeSpan.FromMilliseconds(1_400);

        Games = [];
        Games.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsGameLibraryEmpty));
        PlatformOptions = GamePlatforms;
        SettingsCategoryOptions = SettingsCategories;
        ModPreviewItems = [];
        ModLibraryItems = [];
        BagLibraryItems = [];
        BagModSelections = [];
        BagLibraryItems.CollectionChanged += (_, _) =>
            OnPropertyChanged(nameof(HasBagLibraryItems));
        CatalogSuggestions = [];
        CatalogSuggestions.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasCatalogSuggestions));
        Notifications.CollectionChanged += (_, args) =>
        {
            if (args.NewItems is not null)
                foreach (RelayNotification notification in args.NewItems)
                    if (!notification.IsRead)
                        _hiddenNotificationKeys.Remove(GetNotificationKey(notification));
            OnPropertyChanged(nameof(HasNotifications));
            OnPropertyChanged(nameof(NotificationsForPopup));
            OnPropertyChanged(nameof(HasNotificationsForPopup));
            OnPropertyChanged(nameof(NotificationPopupWidth));
            OnPropertyChanged(nameof(UnreadNotificationCount));
            OnPropertyChanged(nameof(HasUnreadNotifications));
        };
        _history.Add(CaptureState());
    }

    public void SetNotificationsOpen(bool isOpen)
    {
        if (isOpen)
        {
            foreach (var notification in Notifications.Where(item => item.IsRead))
                _hiddenNotificationKeys.Add(GetNotificationKey(notification));
            OnPropertyChanged(nameof(NotificationsForPopup));
            OnPropertyChanged(nameof(HasNotificationsForPopup));
            OnPropertyChanged(nameof(NotificationPopupWidth));
        }
        IsNotificationsOpen = isOpen;
        if (!isOpen
            && !IsDeploymentRecoveryConfirmationOpen
            && SelectedNotification?.IsConflictNotification != true)
        {
            SelectedNotification = null;
            IsRestoreConfirmationOpen = false;
        }
        OnPropertyChanged(nameof(IsThreatDetailsVisible));
        OnPropertyChanged(nameof(LibraryMenuBlurRadius));
        OnPropertyChanged(nameof(AmbientBlurRadius));
    }

    [RelayCommand]
    private async Task SelectNotification(RelayNotification notification)
    {
        IsDependencyDetailsExpanded = false;
        if (!notification.IsRead
            && !notification.IsDependencyNotification
            && !notification.IsDiagnosticNotification
            && !notification.IsUpdateNotification)
        {
            notification = MarkLocalNotificationRead(notification);
        }
        SelectedNotification = notification;
        if (notification.Update is not null)
        {
            UpdateApplyMessage = string.Empty;
            UpdateApplyProgress = 0;
            HasUpdateApplyProgress = false;
            UpdateShieldStatus = ModUpdateShieldStatus.Waiting;
        }
        if (notification.IsConflictNotification)
        {
            IsNotificationsOpen = false;
            await OpenConflictResolutionModalAsync(notification);
            return;
        }
        if ((notification.Title.Contains("zagrożenie", StringComparison.OrdinalIgnoreCase)
                || notification.Title.Contains("BŁĄD INSTALACJI", StringComparison.OrdinalIgnoreCase))
            && EngineState == RelayEngineState.Error)
        {
            IsFinishFlashVisible = false;
            CheckRevealProgress = 0;
            EngineProgress = 0;
            _engineTitleOverride = null;
            _engineDescriptionOverride = null;
            EngineState = RelayEngineState.Idle;
            OnPropertyChanged(nameof(EngineTitle));
            OnPropertyChanged(nameof(EngineDescription));
            OnPropertyChanged(nameof(EngineBrush));
        }
    }

    [RelayCommand]
    private void ShowDependencyDetails() => IsDependencyDetailsExpanded = true;

    [RelayCommand]
    private void BackToNotifications()
    {
        SelectedNotification = null;
        IsDependencyDetailsExpanded = false;
    }

    private RelayNotification MarkLocalNotificationRead(RelayNotification notification)
    {
        for (var index = 0; index < Notifications.Count; index++)
        {
            if (!ReferenceEquals(Notifications[index], notification))
                continue;
            var updated = notification with { IsRead = true };
            Notifications[index] = updated;
            if (ReferenceEquals(LatestNotification, notification))
                LatestNotification = updated;
            if (ReferenceEquals(SelectedNotification, notification))
                SelectedNotification = updated;
            return updated;
        }
        return notification;
    }

    private static string GetNotificationKey(RelayNotification notification) =>
        notification.Dependency is { } dependency
            ? $"dependency:{dependency.Id}"
            : notification.Diagnostic is { } diagnostic
                ? $"diagnostic:{diagnostic.Id}"
            : notification.Update is { } update
                ? $"update:{update.Id}"
                : notification.Conflict is { } conflict
                    ? $"conflict:{conflict.EdgeId}"
                    : $"local:{notification.NotificationId}";

    [RelayCommand]
    private Task IgnoreNotificationAsync(RelayNotification notification) =>
        MarkNotificationReadAsync(notification);

    [RelayCommand]
    private async Task ApplySmartRepairAsync(RelayNotification notification)
    {
        if (_smartRepair is null || notification.SmartRepair is not { } plan)
            return;
        if (!IsStartupRecoveryComplete)
        {
            AddModOperationNotification(
                "Operacja wstrzymana",
                SelectedGame?.Model,
                new Mod { GameId = plan.GameId, Name = "SMART REPAIR" },
                GameOperationBlockedMessage,
                []);
            return;
        }

        if (_runningGameDetector is not null
            && SelectedGame is { } selectedGame
            && await _runningGameDetector.IsRunningAsync(selectedGame.Model))
        {
            await _errorHandler.HandleAsync(
                new InvalidOperationException("SMART REPAIR jest zablokowany, gdy gra działa."),
                "SMART REPAIR");
            return;
        }

        try
        {
            var result = await _smartRepair.ApplyAsync(plan);
            var message = result.Completed
                ? "SMART REPAIR zakończył się pomyślnie i przeszedł ponowną weryfikację."
                : $"SMART REPAIR nie został ukończony: {result.Description}";
            var updated = notification with
            {
                Message = message,
                OperationReason = result.FailureReason,
                OperationAction = result.Description,
                OperationAffectedMods = result.VerifiedPaths
            };
            var index = Notifications.IndexOf(notification);
            if (index >= 0)
                Notifications[index] = updated;
            if (ReferenceEquals(SelectedNotification, notification))
                SelectedNotification = updated;

            if (result.Completed)
            {
                await MarkNotificationReadAsync(updated);
                await ApplyDiagnosticsNotificationsAsync();
            }
        }
        catch (Exception exception)
        {
            await _errorHandler.HandleAsync(exception, "SMART REPAIR");
        }
    }

    [RelayCommand]
    private async Task DismissUpdateNotificationAsync(RelayNotification notification)
    {
        if (notification.Update is null || !await MarkNotificationReadAsync(notification))
            return;

        _hiddenNotificationKeys.Add(GetNotificationKey(notification));
        if (SelectedNotification?.Update?.Id == notification.Update.Id)
            BackToNotifications();
        OnPropertyChanged(nameof(NotificationsForPopup));
        OnPropertyChanged(nameof(HasNotificationsForPopup));
        OnPropertyChanged(nameof(NotificationPopupWidth));
    }

    [RelayCommand]
    private async Task OpenUpdatePageAsync(RelayNotification notification)
    {
        if (notification.Update is not { } update || _connectService is null)
            return;

        try
        {
            var source = await _connectService.GetSourceAsync(update.GameId, update.ModId);
            if (source is null
                || source.Platform != update.Platform
                || source.Status is not (ConnectSourceStatus.Confirmed or ConnectSourceStatus.Manual)
                || !string.Equals(source.ModPageUrl, update.UpdateUrl, StringComparison.Ordinal)
                || !ConnectOfficialPageValidator.TryValidate(
                    source.Platform,
                    source.PlatformGameId,
                    source.PlatformModId,
                    source.PackageId,
                    source.ModPageUrl,
                    out var officialPage)
                || officialPage is null)
            {
                throw new InvalidOperationException("Nie można potwierdzić oficjalnej strony moda w CONNECT.");
            }

            Process.Start(new ProcessStartInfo(officialPage.ToString()) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            await _logger.WriteAsync(
                "ERROR",
                $"Could not open verified update page for mod {update.ModId}: {exception}");
            await RunOnUiThreadAsync(() => AddModOperationNotification(
                "Nie udało się otworzyć oficjalnej strony",
                new Game { Id = update.GameId, Name = update.GameName, InstallPath = string.Empty },
                new Mod { GameId = update.GameId, Name = update.ModName },
                exception.Message,
                []));
        }
    }

    [RelayCommand]
    private async Task ClearAllNotificationsAsync()
    {
        var failed = false;
        foreach (var notification in Notifications.ToArray())
        {
            var key = GetNotificationKey(notification);
            if (!notification.IsRead && !await MarkNotificationReadAsync(notification))
            {
                failed = true;
                continue;
            }

            var current = Notifications.FirstOrDefault(item => GetNotificationKey(item) == key);
            if (current?.IsRead == true)
                _hiddenNotificationKeys.Add(key);
        }

        OnPropertyChanged(nameof(NotificationsForPopup));
        OnPropertyChanged(nameof(HasNotificationsForPopup));
        if (failed)
        {
            var error = new RelayNotification(
                "Nie udało się usunąć wszystkich powiadomień",
                "Niektóre powiadomienia zmieniły się lub nie udało się zapisać ich stanu. Sprawdź je i spróbuj ponownie.",
                DateTimeOffset.Now);
            Notifications.Insert(0, error);
            LatestNotification = error;
        }
    }

    [RelayCommand]
    private async Task ApplySelectedModUpdateAsync(CancellationToken cancellationToken)
    {
        if (!IsStartupRecoveryComplete)
        {
            UpdateApplyMessage = "Poczekaj na zakończenie odzyskiwania operacji startowych.";
            return;
        }

        if (_modUpdateApplyService is null
            || SelectedNotification?.Update is not { Status: ModUpdateStatus.UpdateAvailable } update
            || IsModUpdateApplying)
        {
            return;
        }

        IsModUpdateApplying = true;
        UpdateApplyMessage = "Weryfikuję aktualizację przed pobraniem.";
        UpdateApplyProgress = 0;
        HasUpdateApplyProgress = false;
        UpdateShieldStatus = ModUpdateShieldStatus.Waiting;
        var updateProgress = new Progress<ModUpdateApplyProgress>(item =>
        {
            if (item.GameId != update.GameId || item.ModId != update.ModId)
                return;

            UpdateApplyMessage = item.Message;
            UpdateShieldStatus = item.ShieldStatus;
            HasUpdateApplyProgress = item.Progress is not null;
            if (item.Progress is { } percent)
                UpdateApplyProgress = Math.Clamp(percent, 0, 100);
        });

        try
        {
            var result = await _modUpdateApplyService.ApplyAsync(
                update,
                progress: updateProgress,
                cancellationToken: cancellationToken);

            if (result.RequiresManualDownload && !string.IsNullOrWhiteSpace(result.OfficialPageUrl))
            {
                UpdateApplyMessage = "Platforma wymaga pobrania ręcznego. Otwieram oficjalną stronę.";
                try
                {
                    Process.Start(new ProcessStartInfo(result.OfficialPageUrl) { UseShellExecute = true });
                }
                catch (Exception exception)
                {
                    await _logger.WriteAsync(
                        "WARN",
                        $"Could not open the official update page for mod {update.ModId}: {exception.Message}",
                        cancellationToken);
                }

                var selectedFiles = await _filePicker.PickFilesAsync(cancellationToken);
                if (selectedFiles.Count != 1)
                {
                    UpdateApplyMessage = selectedFiles.Count == 0
                        ? "Nie wybrano archiwum. Zainstalowana wersja pozostała bez zmian."
                        : "Wybierz dokładnie jedno archiwum aktualizacji.";
                    return;
                }

                if (!IsSupportedModArchive(selectedFiles[0]))
                {
                    UpdateApplyMessage = "Wybrany plik nie jest obsługiwanym archiwum moda.";
                    return;
                }

                UpdateApplyMessage = "Weryfikuję wybrane archiwum i jego dokładną tożsamość CONNECT.";
                result = await _modUpdateApplyService.ApplyAsync(
                    update,
                    selectedFiles[0],
                    updateProgress,
                    cancellationToken);
            }

            UpdateApplyMessage = result.Message;
            UpdateShieldStatus = result.ShieldStatus;
            if (!result.Succeeded)
            {
                await _logger.WriteAsync(
                    "WARN",
                    $"Mod update failed for game {update.GameId}, mod {update.ModId}: {result.Message}",
                    cancellationToken);
                var game = (await _gameRepository.GetAllAsync(cancellationToken))
                    .FirstOrDefault(candidate => candidate.Id == update.GameId);
                AddModOperationNotification(
                    "Nie udało się zaktualizować moda",
                    game,
                    new Mod { GameId = update.GameId, Name = update.ModName },
                    result.Message,
                    []);
                return;
            }

            UpdateApplyProgress = 100;
            HasUpdateApplyProgress = true;
            var updatedMods = _modRepository is null
                ? []
                : await _modRepository.GetByGameAsync(update.GameId, cancellationToken);
            var updatedMod = updatedMods.FirstOrDefault(candidate => candidate.Id == update.ModId);
            if (updatedMod is not null
                && _allModCards.FirstOrDefault(card => card.Id == update.ModId) is { } updatedCard)
            {
                updatedCard.Update(updatedMod);
                await RefreshPreviousVersionRestoreAvailabilityAsync([updatedCard]);
            }

            var updatedGame = (await _gameRepository.GetAllAsync(cancellationToken))
                .FirstOrDefault(candidate => candidate.Id == update.GameId);
            if (updatedGame is not null && SelectedGame?.Id == update.GameId)
                await RefreshModScanAsync(update.GameId);
            if (updatedGame is not null)
                await RefreshDependencyResultsAfterOperationAsync(updatedGame);

            await ApplyModUpdateNotificationsAsync(cancellationToken);
            AddModOperationNotification(
                "Mod zaktualizowany",
                updatedGame,
                updatedMod ?? new Mod { GameId = update.GameId, Name = update.ModName },
                result.Message,
                []);
            await _logger.WriteAsync(
                "INFO",
                $"Mod update completed for game {update.GameId}, mod {update.ModId}: {result.Message}",
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            UpdateApplyMessage = "Aktualizacja anulowana. Relay zakończył próbę przywrócenia poprzedniego stanu.";
            await _logger.WriteAsync(
                "WARN",
                $"Mod update cancelled for game {update.GameId}, mod {update.ModId}.",
                CancellationToken.None);
        }
        catch (Exception exception)
        {
            UpdateApplyMessage = "Aktualizacja nie powiodła się: " + exception.Message;
            await _errorHandler.HandleAsync(exception, "Aktualizacja moda");
        }
        finally
        {
            IsModUpdateApplying = false;
        }
    }

    private async Task<bool> MarkNotificationReadAsync(RelayNotification notification)
    {
        if (notification.Diagnostic is { } diagnostic)
        {
            try
            {
                if (_diagnostics is null)
                    throw new InvalidOperationException("Rejestr diagnostyczny jest niedostępny.");
                if (!await _diagnostics.AcknowledgeAsync(diagnostic.Id))
                {
                    await ApplyDiagnosticsNotificationsAsync();
                    return false;
                }
                await ApplyDiagnosticsNotificationsAsync();
                return true;
            }
            catch (Exception exception)
            {
                await _errorHandler.HandleAsync(exception, "Potwierdzenie powiadomienia diagnostycznego");
                return false;
            }
        }

        if (notification.Update is { } update)
        {
            try
            {
                if (_modUpdateDetection is null)
                    throw new InvalidOperationException("Rejestr powiadomień aktualizacji jest niedostępny.");
                if (!await _modUpdateDetection.MarkNotificationReadAsync(update.Id))
                {
                    await _logger.WriteAsync(
                        "INFO",
                        $"Mod update notification {update.Id} changed before acknowledgement.");
                    await ApplyModUpdateNotificationsAsync();
                    return false;
                }
                await ApplyModUpdateNotificationsAsync();
                return true;
            }
            catch (Exception exception)
            {
                await _errorHandler.HandleAsync(exception, "Potwierdzenie powiadomienia o aktualizacji");
                return false;
            }
        }
        if (notification.Dependency is not { } dependency)
        {
            MarkLocalNotificationRead(notification);
            return true;
        }
        try
        {
            if (_dependencyNotifications is null)
                throw new InvalidOperationException("Rejestr powiadomień zależności jest niedostępny.");
            if (!await _dependencyNotifications.AcknowledgeAsync(dependency.Id, dependency.UpdatedAt))
            {
                await _logger.WriteAsync("INFO", $"Dependency notification {dependency.Id} changed before acknowledgement.");
                await ApplyDependencyNotificationsAsync();
                return false;
            }
            await ApplyDependencyNotificationsAsync();
            return true;
        }
        catch (Exception exception)
        {
            await _errorHandler.HandleAsync(exception, "Potwierdzenie powiadomienia zależności");
            return false;
        }
    }

    private async Task OpenConflictResolutionModalAsync(RelayNotification notification)
    {
        if (_modConflictCheckService is null
            || _modRepository is null
            || _gameRepository is null
            || notification.Conflict is not { } conflict
            || notification.VerificationGameId is not { } gameId)
        {
            if (notification.IsConflictNotification)
            {
                var exception = new InvalidOperationException(
                    "Brakuje wymaganych danych lub usług do otwarcia decyzji konfliktu.");
                IsNotificationsOpen = false;
                SelectedNotification = null;
                CurrentModal = RelayModal.None;
                await _errorHandler.HandleAsync(exception, "Otwieranie rozwiązania konfliktu");
                AddModOperationNotification(
                    "Nie udało się otworzyć decyzji konfliktu",
                    null,
                    new Mod
                    {
                        GameId = notification.VerificationGameId ?? Guid.Empty,
                        Name = notification.ModName
                    },
                    exception.Message,
                    []);
            }
            return;
        }

        Game? game = null;
        try
        {
            game = (await _gameRepository.GetAllAsync(CancellationToken.None))
                .FirstOrDefault(item => item.Id == gameId);
            if (game is null)
                throw new InvalidOperationException("Gra powiązana z powiadomieniem konfliktu nie istnieje.");
            var mods = await _modRepository.GetByGameAsync(gameId);
            var plan = await _modConflictCheckService.CreateResolutionPlanAsync(
                game,
                mods,
                conflict.ModIds,
                CancellationToken.None);
            ConflictResolutionCandidates.Clear();
            var candidates = plan.Recommendations.Count > 0
                ? plan.Recommendations
                : conflict.ModIds
                    .Select(id => mods.FirstOrDefault(mod => mod.Id == id))
                    .Where(mod => mod is not null
                        && mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
                    .Select(mod => new ModConflictRecommendation
                    {
                        ModId = mod!.Id,
                        ModName = mod.Name,
                        Version = mod.Identity?.Version ?? mod.Version,
                        IsRecommended = false,
                        Reason = "Brak wystarczających danych do wiarygodnej rekomendacji.",
                        DependentActiveModCount = 0,
                        ConfirmedConflictCount = 0,
                        PotentialConflictCount = 0
                    })
                    .ToArray();
            var recommended = candidates.FirstOrDefault(item => item.IsRecommended);
            var keepId = recommended?.ModId
                ?? candidates.FirstOrDefault()?.ModId
                ?? Guid.Empty;
            SelectedConflictKeepModId = keepId;
            foreach (var candidate in candidates)
            {
                ConflictResolutionCandidates.Add(new ConflictResolutionModOption(
                    candidate.ModId,
                    candidate.ModName,
                    candidate.Version ?? string.Empty,
                    candidate.IsRecommended,
                    candidate.Reason,
                    candidate.ModId == keepId));
            }
            ConflictResolutionPrompt = candidates.Count switch
            {
                2 => "Oba mody modyfikują ten sam element gry:",
                3 => "Trzy mody modyfikują ten sam element gry:",
                > 3 => $"{candidates.Count} mody modyfikują ten sam element gry:",
                _ => "Wybierz mod, który pozostanie aktywny:"
            };
            ConflictResolutionReason = conflict.Reason;
            ConflictResolutionRecommendationReason = recommended?.Reason
                ?? "Brak wiarygodnych danych; żadna opcja nie jest oznaczona jako proponowana.";
            ConflictResolutionStatusMessage = string.Empty;
            IsNotificationsOpen = false;
            CurrentModal = RelayModal.ConflictResolution;
        }
        catch (Exception exception)
        {
            IsNotificationsOpen = false;
            CurrentModal = RelayModal.None;
            SelectedNotification = null;
            ConflictResolutionStatusMessage = "Nie udało się otworzyć decyzji konfliktu: " + exception.Message;
            await _errorHandler.HandleAsync(exception, "Otwieranie rozwiązania konfliktu");
            AddModOperationNotification(
                "Nie udało się otworzyć decyzji konfliktu",
                game,
                new Mod { GameId = gameId, Name = notification.ModName },
                exception.Message,
                []);
        }
    }

    [RelayCommand]
    private void SelectConflictResolutionMod(Guid modId)
    {
        SelectedConflictKeepModId = modId;
        for (var index = 0; index < ConflictResolutionCandidates.Count; index++)
        {
            var candidate = ConflictResolutionCandidates[index];
            ConflictResolutionCandidates[index] = candidate with
            {
                IsSelected = candidate.ModId == modId
            };
        }
    }

    [RelayCommand]
    private async Task ApplyConflictResolutionAsync()
    {
        if (IsApplyingConflictResolution
            || SelectedNotification?.Conflict is not { } conflict)
            return;
        if (_modConflictCheckService is null || _modRepository is null)
        {
            ConflictResolutionStatusMessage =
                "Nie można rozwiązać konfliktu: wymagane usługi są niedostępne.";
            return;
        }
        if (SelectedNotification.VerificationGameId is not { } gameId)
        {
            ConflictResolutionStatusMessage =
                "Nie można rozwiązać konfliktu: powiadomienie nie zawiera identyfikatora gry.";
            return;
        }
        if (_gameRepository is null)
        {
            ConflictResolutionStatusMessage =
                "Nie można rozwiązać konfliktu: repozytorium gier jest niedostępne.";
            return;
        }
        Game? game;
        try
        {
            game = (await _gameRepository.GetAllAsync(CancellationToken.None))
                .FirstOrDefault(item => item.Id == gameId);
        }
        catch (Exception exception)
        {
            ConflictResolutionStatusMessage = "Nie udało się odczytać gry: " + exception.Message;
            await _errorHandler.HandleAsync(exception, "Odczyt gry przy rozwiązywaniu konfliktu");
            return;
        }
        if (game is null)
        {
            ConflictResolutionStatusMessage =
                "Nie można rozwiązać konfliktu: powiązana gra nie istnieje w bibliotece.";
            return;
        }
        if (SelectedConflictKeepModId == Guid.Empty
            || !conflict.ModIds.Contains(SelectedConflictKeepModId))
        {
            ConflictResolutionStatusMessage = "Wybierz aktywny mod, który ma pozostać włączony.";
            return;
        }
        if (_gameOperations is null)
        {
            ConflictResolutionStatusMessage =
                "Nie można teraz rozwiązać konfliktu: bramka operacji gry jest niedostępna.";
            return;
        }

        if (!_gameOperations.TryBeginOperation(gameId, out var operation))
        {
            ConflictResolutionStatusMessage =
                "Nie można teraz rozwiązać konfliktu, ponieważ inna operacja dla tej gry jest w toku. Poczekaj i spróbuj ponownie.";
            await _logger.WriteAsync(
                "WARN",
                $"Conflict resolution was deferred because another operation is active for game {gameId}.");
            return;
        }

        IsApplyingConflictResolution = true;
        var closeModal = false;
        try
        {
            var mods = await _modRepository.GetByGameAsync(gameId);
            var activeMods = mods
                .Where(mod => mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(mod => mod.Id);
            if (!activeMods.ContainsKey(SelectedConflictKeepModId))
            {
                ConflictResolutionStatusMessage =
                    "Wybrany mod nie jest już aktywny. Uruchom ponownie CHECK przed rozwiązaniem konfliktu.";
                return;
            }

            var check = await _modConflictCheckService.CheckAsync(
                game,
                mods,
                CancellationToken.None);
            var confirmedFindings = check.Findings
                .Where(finding =>
                    finding.IsActiveConflict
                    && finding.ModIds.Contains(SelectedConflictKeepModId)
                    && finding.State is ModConflictState.FileConflict
                        or ModConflictState.DeclaredConflict)
                .ToArray();
            if (confirmedFindings.Length == 0)
            {
                ConflictResolutionStatusMessage =
                    "CHECK nie potwierdził już konfliktu między aktywnymi modami. Nie zmieniono żadnego moda.";
                return;
            }
            var disableIds = confirmedFindings
                .SelectMany(finding => finding.ModIds)
                .Where(id => id != SelectedConflictKeepModId && activeMods.ContainsKey(id))
                .Distinct()
                .ToArray();
            if (disableIds.Length == 0)
            {
                ConflictResolutionStatusMessage =
                    "Nie ma innego aktywnego moda w potwierdzonym konflikcie do wyłączenia.";
                return;
            }
            var plan = new ModConflictResolutionPlan
            {
                GameId = gameId,
                KeepModId = SelectedConflictKeepModId,
                DisableModIds = disableIds,
                RequiresUserConfirmation = true,
                Warnings = ["Wyłączone zostaną wyłącznie aktywne mody uczestniczące w aktualnie potwierdzonym konflikcie."]
            };

            var result = await _modConflictCheckService.ApplyResolutionAsync(
                game,
                mods,
                plan,
                CancellationToken.None);
            if (result.Applied)
            {
                await RefreshDependencyResultsAfterOperationAsync(game);
                await MarkNotificationReadAsync(SelectedNotification);
                closeModal = true;
                if (!result.Verified)
                {
                    AddModOperationNotification(
                        "Rozwiązanie konfliktu wymaga ponownego sprawdzenia",
                        game,
                        activeMods[SelectedConflictKeepModId],
                        string.Join(Environment.NewLine, result.Errors),
                        []);
                }
            }
            else
            {
                ConflictResolutionStatusMessage = result.Errors.Count > 0
                    ? string.Join(Environment.NewLine, result.Errors)
                    : "Nie udało się zastosować rozwiązania konfliktu. Nie potwierdzono żadnych zmian.";
            }
        }
        catch (Exception exception)
        {
            ConflictResolutionStatusMessage = "Nie udało się rozwiązać konfliktu: " + exception.Message;
            await _errorHandler.HandleAsync(exception, "Rozwiązywanie konfliktu modów");
        }
        finally
        {
            IsApplyingConflictResolution = false;
            operation?.Dispose();
            if (closeModal)
            {
                SelectedNotification = null;
                IsNotificationsOpen = false;
                CurrentModal = RelayModal.None;
            }
        }
    }

    [RelayCommand]
    private void DoNothingAboutConflict()
    {
        if (SelectedNotification is not null)
            SelectedNotification = null;
        IsNotificationsOpen = false;
        CurrentModal = RelayModal.None;
    }

    [RelayCommand]
    private async Task AcknowledgeDependencyNotificationAsync()
    {
        if (SelectedNotification is not { IsDependencyNotification: true } notification)
            return;
        if (await MarkNotificationReadAsync(notification))
        {
            SelectedNotification = null;
            IsDependencyDetailsExpanded = false;
        }
    }

    [RelayCommand]
    private async Task ActivateRequiredDependencyModAsync()
    {
        if (SelectedNotification?.Dependency is not { } notification
            || notification.Result is not
            {
                Status: ModDependencyCheckStatus.Disabled,
                TargetModId: { } targetModId
            }
            || _modRepository is null)
        {
            return;
        }

        Game? game = null;
        try
        {
            game = await ResolveGameForModAsync(notification.GameId);
            var target = (await _modRepository.GetByGameAsync(game.Id))
                .FirstOrDefault(mod => mod.Id == targetModId);
            if (target is null)
            {
                AddModOperationNotification(
                    "Brakuje wymaganego moda",
                    game,
                    new Mod { Id = targetModId, GameId = game.Id, Name = "Wymagany mod" },
                    "Mod wskazany przez bieżące powiadomienie nie znajduje się już w bibliotece.",
                    []);
                return;
            }

            if (target.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
            {
                await RefreshDependencyResultsAfterOperationAsync(game);
                return;
            }

            if (!target.Status.Equals("WYŁĄCZONY", StringComparison.OrdinalIgnoreCase))
            {
                AddModOperationNotification(
                    "Nie można aktywować wymaganego moda",
                    game,
                    target,
                    $"Bieżący stan moda to „{target.Status}”; Relay nie zmieni go na podstawie nieaktualnego zgłoszenia.",
                    []);
                return;
            }

            var card = _allModCards.FirstOrDefault(candidate => candidate.Id == target.Id)
                ?? ModLibraryItems.FirstOrDefault(candidate => candidate.Id == target.Id)
                ?? new ModCardViewModel(target);
            await InstallModForGameAsync(card, game);
        }
        catch (Exception exception)
        {
            await _logger.WriteAsync("ERROR", $"Required mod activation failed: {exception}");
            AddModOperationNotification(
                "Nie udało się aktywować wymaganego moda",
                game,
                new Mod { Id = targetModId, GameId = notification.GameId, Name = "Wymagany mod" },
                exception.Message,
                []);
        }
    }

    [RelayCommand]
    private async Task OpenSmartDependencyPageAsync(SmartDependencyMatch match)
    {
        if (!TryValidateSmartDependencyUrl(match, out var uri))
        {
            await _errorHandler.HandleAsync(
                new InvalidOperationException("Adres strony zależności nie przeszedł kontroli platformy i identyfikatorów."),
                "Otwarcie strony zależności");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            await _errorHandler.HandleAsync(exception, "Otwarcie strony zależności");
        }
    }

    private static bool TryValidateSmartDependencyUrl(
        SmartDependencyMatch match,
        out Uri uri)
    {
        uri = null!;
        if (match.RecognitionStatus != SmartDependencyRecognitionStatus.Confirmed
            || !ConnectOfficialPageValidator.TryValidate(
                match.Platform, match.PlatformGameId, match.PlatformModId,
                match.PackageId, match.OfficialPageUrl, out var parsedUri)
            || parsedUri is null)
            return false;
        uri = parsedUri;
        return true;
    }

    [RelayCommand]
    private void OpenRestoreConfirmation()
    {
        if (SelectedNotification?.CanRestore != true)
            return;
        IsRestoreConfirmationOpen = true;
        IsNotificationsOpen = false;
    }

    [RelayCommand]
    private void OpenDeploymentRecoveryConfirmation()
    {
        if (SelectedNotification?.CanRecoverDeployment != true)
            return;
        IsDeploymentRecoveryConfirmationOpen = true;
        IsNotificationsOpen = false;
    }

    [RelayCommand]
    private void CloseDeploymentRecoveryConfirmation()
    {
        IsDeploymentRecoveryConfirmationOpen = false;
    }

    [RelayCommand]
    private async Task ConfirmDeploymentRecoveryAsync(CancellationToken cancellationToken = default)
    {
        var notification = SelectedNotification;
        if (notification?.CanRecoverDeployment != true)
            return;

        await _logger.WriteAsync(
            "INFO",
            $"Deployment recovery requested for game {notification.VerificationGameId}, mod {notification.VerificationModId}, path {notification.VerificationPath}.",
            cancellationToken);
        IsDeploymentRecoveryConfirmationOpen = false;
        try
        {
            if (_gameRepository is null || _modRepository is null || _modLibraryService is null)
                throw new InvalidOperationException("Usługa odzyskiwania wdrożeń nie jest dostępna.");

            var game = (await _gameRepository.GetAllAsync(cancellationToken))
                .FirstOrDefault(candidate => candidate.Id == notification.VerificationGameId);
            if (game is null)
            {
                UpdateVerificationNotification(
                    notification,
                    "Gra nie jest już w bibliotece; odzyskiwanie zostało zablokowane.");
                return;
            }
            if (_runningGameDetector is not null
                && await _runningGameDetector.IsRunningAsync(game, cancellationToken))
            {
                UpdateVerificationNotification(
                    notification,
                    "Gra jest uruchomiona. Zamknij ją i ponów odzyskiwanie.");
                return;
            }

            if (!TryBeginGameOperation(game.Id, out var operation))
            {
                UpdateVerificationNotification(
                    notification,
                    IsStartupRecoveryComplete
                        ? "Inna operacja dla tej gry jest już w toku. Ponów odzyskiwanie po jej zakończeniu."
                        : GameOperationBlockedMessage);
                return;
            }
            using var operationLease = operation;
            var mods = await _modRepository.GetByGameAsync(game.Id, cancellationToken);
            var mod = mods.FirstOrDefault(candidate => candidate.Id == notification.VerificationModId);
            ModDeploymentRecoveryResult result;
            if (notification.VerificationCode == "OrphanDeploymentRegistryEntry" || mod is null)
            {
                result = await _modLibraryService.RecoverOrphanedDeploymentAsync(
                    game,
                    notification.VerificationModId!.Value,
                    notification.VerificationPath!,
                    cancellationToken);
            }
            else
            {
                var dependents = await GetActiveDependentsAsync(game, mod, cancellationToken);
                if (dependents.Count > 0)
                {
                    var modCard = _allModCards.FirstOrDefault(candidate => candidate.Id == mod.Id);
                    if (modCard is null)
                    {
                        UpdateVerificationNotification(
                            notification,
                            "Aktywne mody zależą od tego moda. Otwórz jego bibliotekę, aby potwierdzić ich wspólne wyłączenie.");
                        return;
                    }

                    OpenDependentOperationConfirmation(
                        modCard,
                        DependentModOperation.Disable,
                        dependents);
                    AddModOperationNotification(
                        "Wykryto próbę wyłączenia wymaganej zależności",
                        game,
                        mod,
                        "Odzyskiwanie wdrożenia wymaga wyłączenia aktywnych modów zależnych.",
                        dependents.Select(item => item.Mod.Name));
                    return;
                }

                var disabled = await _modLibraryService.DisableAsync(mod, cancellationToken);
                var updated = mod with
                {
                    Status = disabled.Status,
                    CopiedFilesJson = JsonSerializer.Serialize(disabled.CopiedFiles),
                    BackupFilesJson = JsonSerializer.Serialize(disabled.BackupFiles),
                    DeploymentFilesJson = JsonSerializer.Serialize(disabled.DeploymentFiles),
                    DeploymentMethod = disabled.DeploymentMethod,
                    ErrorMessage = disabled.ErrorMessage
                };
                await _modRepository.UpsertAsync(updated, cancellationToken);
                _allModCards.FirstOrDefault(card => card.Id == mod.Id)?.Update(updated);
                result = new ModDeploymentRecoveryResult
                {
                    Completed = disabled.Status is not "OSTRZEŻENIE" and not "BŁĄD",
                    Description = disabled.ErrorMessage
                        ?? "Wdrożenie moda zostało bezpiecznie wyłączone."
                };
            }

            if (result.Completed)
            {
                Notifications.Remove(notification);
                SelectedNotification = null;
                await _logger.WriteAsync(
                    "INFO",
                    $"Deployment recovery completed for game {notification.VerificationGameId}, mod {notification.VerificationModId}, path {notification.VerificationPath}: {result.Description}",
                    cancellationToken);
            }
            else
            {
                UpdateVerificationNotification(notification, result.Description);
                await _logger.WriteAsync(
                    "WARN",
                    $"Deployment recovery blocked for game {notification.VerificationGameId}, mod {notification.VerificationModId}, path {notification.VerificationPath}: {result.Description}",
                    cancellationToken);
            }

            await RefreshDependencyResultsAfterOperationAsync(game);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            UpdateVerificationNotification(
                notification,
                $"Nie udało się bezpiecznie cofnąć wdrożenia: {exception.Message}");
            await _errorHandler.HandleAsync(exception, "Deployment recovery");
        }
    }

    private void UpdateVerificationNotification(RelayNotification notification, string message)
    {
        var updated = notification with { Message = message };
        var index = Notifications.IndexOf(notification);
        if (index >= 0)
            Notifications[index] = updated;
        if (ReferenceEquals(SelectedNotification, notification))
            SelectedNotification = updated;
    }

    [RelayCommand]
    private void CloseRestoreConfirmation()
    {
        IsRestoreConfirmationOpen = false;
    }

    [RelayCommand]
    private void ClearSelectedNotification()
    {
        if (SelectedNotification is not null)
            Notifications.Remove(SelectedNotification);
        SelectedNotification = null;
        IsRestoreConfirmationOpen = false;
        IsDeploymentRecoveryConfirmationOpen = false;

        IsFinishFlashVisible = false;
        CheckRevealProgress = 0;
        EngineProgress = 0;
        _engineTitleOverride = null;
        _engineDescriptionOverride = null;
        EngineState = RelayEngineState.Idle;
        OnPropertyChanged(nameof(EngineTitle));
        OnPropertyChanged(nameof(EngineDescription));
        OnPropertyChanged(nameof(EngineBrush));
    }

    [RelayCommand]
    private void OpenWindowsProtectionHistory()
    {
        if (SelectedNotification?.CanRestore != true)
            return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "windowsdefender://threat",
                UseShellExecute = true
            });
        }

        catch (Exception exception)
        {
            _ = _errorHandler.HandleAsync(
                exception,
                "Nie udało się otworzyć historii ochrony Windows");
        }
        finally
        {
            IsRestoreConfirmationOpen = false;
        }
    }

    public ObservableCollection<GameCardViewModel> Games { get; }
    public ObservableCollection<string> ModPreviewItems { get; }
    public ObservableCollection<ModCardViewModel> ModLibraryItems { get; }
    public ObservableCollection<BagCardViewModel> BagLibraryItems { get; }
    public ObservableCollection<BagModSelectionViewModel> BagModSelections { get; }
    public ObservableCollection<CatalogSuggestionViewModel> CatalogSuggestions { get; }
    public ObservableCollection<RelayNotification> Notifications { get; } = [];
    public ObservableCollection<LoadOrderDisplayMod> LoadOrderModalMods { get; } = [];
    public ObservableCollection<ConflictResolutionModOption> ConflictResolutionCandidates { get; } = [];
    public bool HasNotifications => Notifications.Count > 0;
    public IReadOnlyList<RelayNotification> NotificationsForPopup =>
        Notifications.Where(notification =>
            !_hiddenNotificationKeys.Contains(GetNotificationKey(notification))).ToArray();
    public bool HasNotificationsForPopup => NotificationsForPopup.Count > 0;
    public int UnreadNotificationCount => Notifications.Count(notification => !notification.IsRead);
    public bool HasUnreadNotifications => UnreadNotificationCount > 0;
    public bool IsThreatDetailsVisible => SelectedNotification is not null;
    public bool IsAvailableUpdateSelected => SelectedNotification?.IsAvailableUpdateNotification == true;
    public bool HasSelectedUpdatePage => SelectedNotification?.HasUpdatePage == true;
    public bool CanActivateRequiredDependencyMod =>
        _modRepository is not null
        && SelectedNotification?.Dependency?.Result is
        {
            Status: ModDependencyCheckStatus.Disabled,
            TargetModId: not null
        };
    public bool CanApplySelectedModUpdate =>
        !IsModUpdateApplying
        && _modUpdateApplyService is not null
        && SelectedNotification?.Update is { Status: ModUpdateStatus.UpdateAvailable } update
        && update.GameCompatibility != ModUpdateCompatibility.Incompatible
        && update.LoaderCompatibility != ModUpdateCompatibility.Incompatible
        && !string.IsNullOrWhiteSpace(update.AvailableFileId)
        && !string.IsNullOrWhiteSpace(update.AvailableVersion);
    public bool IsSelectedUpdateIncompatible =>
        SelectedNotification?.Update is { } update
        && (update.GameCompatibility == ModUpdateCompatibility.Incompatible
            || update.LoaderCompatibility == ModUpdateCompatibility.Incompatible
            || update.Status == ModUpdateStatus.Incompatible);
    public string UpdateApplyButtonText => IsModUpdateApplying
        ? "AKTUALIZACJA..."
        : IsSelectedUpdateIncompatible ? "NIEZGODNA WERSJA" : "AKTUALIZUJ";
    public bool IsUpdateApplyMessageVisible => !string.IsNullOrWhiteSpace(UpdateApplyMessage);
    public bool IsUpdateApplyResultMessageVisible =>
        IsUpdateApplyMessageVisible && !IsModUpdateApplying;
    public bool IsUpdateApplyProgressIndeterminate =>
        IsModUpdateApplying && !HasUpdateApplyProgress;
    public bool IsUpdateShieldWaiting => UpdateShieldStatus == ModUpdateShieldStatus.Waiting;
    public bool IsUpdateShieldVerifying => UpdateShieldStatus == ModUpdateShieldStatus.Verifying;
    public bool IsUpdateShieldVerified => UpdateShieldStatus == ModUpdateShieldStatus.Verified;
    public bool IsUpdateShieldThreatDetected => UpdateShieldStatus == ModUpdateShieldStatus.ThreatDetected;
    public bool IsUpdateShieldFailed => UpdateShieldStatus == ModUpdateShieldStatus.Failed;
    public string UpdateShieldStatusText => UpdateShieldStatus switch
    {
        ModUpdateShieldStatus.Verifying => "Weryfikowanie przez R SHIELD",
        ModUpdateShieldStatus.Verified => "Zweryfikowane przez R SHIELD",
        ModUpdateShieldStatus.ThreatDetected => "Wykryto zagrożenie",
        ModUpdateShieldStatus.Failed => "Nie udało się przeprowadzić weryfikacji",
        _ => "Oczekuje na weryfikację"
    };
    public bool IsRegularNotificationSelected =>
        SelectedNotification is { IsDependencyNotification: false, IsAvailableUpdateNotification: false };
    public double NotificationPopupWidth =>
        IsAvailableUpdateSelected || NotificationsForPopup.Any(item => item.IsAvailableUpdateNotification)
            ? 540
            : 380;
    public bool HasCatalogSuggestions => CatalogSuggestions.Count > 0;
    public bool IsCatalogGameMatched => _matchedCatalogGame is not null;
    public string ApplicationVersionDisplay => $"RELAY {RelayApplicationInfo.Version}";
    public string ApplicationBuildConfigurationDisplay =>
        $"{RelayApplicationInfo.BuildConfiguration} build";
    public IReadOnlyList<string> PlatformOptions { get; }
    public IReadOnlyList<string> SettingsCategoryOptions { get; }
    public bool HasModPreviewItems => ModPreviewItems.Count > 0;
    public bool IsGameLibraryEmpty => Games.Count == 0;
    public bool IsModLibraryEmpty => _allModCards.Count == 0;
    public bool IsModSearchEmpty => _allModCards.Count > 0 && ModLibraryItems.Count == 0;
    public string ModSearchEmptyMessage => $"Nie znaleziono modów pasujących do „{ModSearchText.Trim()}”.";
    public bool IsLibraryVisible => CurrentPage == RelayPage.GameLibrary;
    public bool IsModLibraryVisible => CurrentPage == RelayPage.ModLibrary;
    public double ModLibraryHeaderHeight =>
        Math.Max(CollapsedModLibraryHeaderHeight, ExpandedModLibraryHeaderHeight - Math.Max(0, ModLibraryScrollOffset.Y));
    public bool IsModLibraryHeaderCollapsed => ModLibraryHeaderHeight <= CollapsedModLibraryHeaderHeight;
    public double ModLibraryHeaderTranslation =>
        -Math.Min(ModLibraryHeaderTopMargin, Math.Max(0, ModLibraryScrollOffset.Y));
    public double ModLibraryHeaderOpacity =>
        Math.Clamp(1 - Math.Max(0, ModLibraryScrollOffset.Y) / ModLibraryHeaderTopMargin, 0, 1);
    public double GameArtworkOpacity => IsModLibraryVisible && GameArtworkImage is not null
        ? (ModLibraryHeaderHeight - CollapsedModLibraryHeaderHeight)
            / (ExpandedModLibraryHeaderHeight - CollapsedModLibraryHeaderHeight)
        : 0;
    public bool IsLibraryVisibleOrModLibrary =>
        CurrentPage is RelayPage.GameLibrary or RelayPage.ModLibrary;
    public bool IsSettingsVisible => CurrentPage == RelayPage.Settings;
    public bool IsAddGameModalOpen => CurrentModal == RelayModal.AddGame;
    public bool IsAddModModalOpen => CurrentModal == RelayModal.AddMod;
    public bool IsEditGameModalOpen => CurrentModal == RelayModal.EditGame;
    public bool IsCreateBagModalOpen => CurrentModal == RelayModal.CreateBag;
    public bool IsEditBagModalOpen => CurrentModal == RelayModal.EditBag;
    public bool IsBagModalOpen => IsCreateBagModalOpen || IsEditBagModalOpen;
    public bool IsDeleteBagConfirmationOpen => CurrentModal == RelayModal.ConfirmDeleteBag;
    public string BagModalTitle => IsEditBagModalOpen ? "Edytuj BAG" : "Utwórz BAG";
    public string BagModalActionText => IsEditBagModalOpen ? "ZMIEŃ BAG" : "UTWÓRZ BAG";
    public bool HasBagValidationMessage => !string.IsNullOrWhiteSpace(BagValidationMessage);
    public int BagEnabledCount => BagModSelections.Count(mod => mod.IsActive);
    public int BagDisabledCount => BagModSelections.Count(mod => !mod.IsActive);
    public bool HasBagLibraryItems => BagLibraryItems.Count > 0;
    public bool IsDeleteConfirmationOpen => CurrentModal == RelayModal.ConfirmDelete;
    public bool IsLoadOrderModalOpen => CurrentModal == RelayModal.LoadOrderResult;
    public bool IsConflictResolutionModalOpen =>
        CurrentModal == RelayModal.ConflictResolution;
    public bool IsLoadOrderNotRequired => LoadOrderResultTitle == "Sortowanie niewymagane";
    public bool IsLoadOrderWarningVisible => !IsLoadOrderNotRequired;
    public bool CanCheckLoadOrder =>
        SelectedGame is not null && _modLoadOrderService is not null && !IsLoadOrderCheckRunning;
    public bool CanApplyLoadOrder => false;
    public double LoadOrderDialogOpacity => IsLoadOrderModalOpen ? 1 : 0;
    public string LoadOrderApplyUnavailableMessage =>
        "Obecne loadery nie udostępniają obsługiwanego mechanizmu zmiany rzeczywistej kolejności. Relay może ją tylko przewidywać.";
    public bool IsDeleteModConfirmationOpen =>
        CurrentModal is RelayModal.ConfirmDeleteMod or RelayModal.ConfirmDependentModOperation;
    public bool IsRestartConfirmationDescriptionVisible =>
        IsRestartModConfirmation && !IsDependencyOperationConfirmation;
    public bool IsDeleteConfirmationDescriptionVisible =>
        !IsRestartModConfirmation && !IsDependencyOperationConfirmation;
    public bool IsDisableModConfirmationOpen =>
        CurrentModal == RelayModal.ConfirmDependentModOperation
        && _pendingDependentModOperation == DependentModOperation.Disable;
    public bool HasDependentMods => !string.IsNullOrWhiteSpace(DependentModsText);
    public bool IsAnyModalOpen => CurrentModal != RelayModal.None || IsLoaderConfirmationOpen;
    public bool HasConflictResolutionStatusMessage =>
        !string.IsNullOrWhiteSpace(ConflictResolutionStatusMessage);
    public bool IsOverlayHitTestVisible =>
        IsAnyModalOpen || IsRestoreConfirmationOpen || IsDeploymentRecoveryConfirmationOpen;
    public string LoaderConfirmationActionText =>
        IsLoaderReplacementConfirmation ? "Zastąp pliki" : "Zainstaluj loader";
    public string LoaderConfirmationCancelText =>
        IsLoaderInstallationInProgress ? "Anuluj operację" : "Anuluj";
    public bool IsGameOptionsOpen => _optionsGameId is not null;
    public bool HasGameIconPreview => !string.IsNullOrWhiteSpace(GameIconPath) && File.Exists(GameIconPath);
    public bool IsEditingGame => _editingGameId.HasValue;
    public string GameModalTitle => IsEditingGame ? "Edytuj grę" : "Dodaj grę";
    public string GameSaveButtonText => IsEditingGame ? "ZAPISZ ZMIANY" : "DODAJ GRĘ";
    public double LibraryMenuBlurRadius =>
        IsGameOptionsOpen || IsModOptionsOpen || IsNotificationsOpen ? 10 : 0;
    public double LibraryMenuOpacity => IsGameOptionsOpen || IsModOptionsOpen ? 0.58 : 1;
    public string DatabasePath => _appDataPaths.DatabasePath;
    public string GameIconsPath => _appDataPaths.GameIconsDirectory;
    public double NaviPanelHeight => IsNaviExpanded ? 92 : 32;
    public double BackdropBlurRadius => IsAnyModalOpen ? 10 : 0;
    public double AmbientBlurRadius => Math.Max(BackdropBlurRadius, Math.Max(NaviBackdropBlurRadius, LibraryMenuBlurRadius));
    public double ModalOverlayOpacity =>
        IsAnyModalOpen || IsRestoreConfirmationOpen || IsDeploymentRecoveryConfirmationOpen ? 1 : 0;
    public double NaviBackdropBlurRadius => IsNaviExpanded ? 6.5 : 0;
    public double NaviOverlayOpacity => IsNaviExpanded ? 1 : 0;
    public bool CanGoBack => _historyIndex > 0;
    public bool CanGoForward => _historyIndex < _history.Count - 1;
    public bool IsEngineCompleted => EngineState == RelayEngineState.Completed;
    public bool IsEngineError => EngineState == RelayEngineState.Error;
    public bool IsEngineIdle => EngineState == RelayEngineState.Idle;
    public bool IsEngineProgressVisible => EngineState == RelayEngineState.Working;
    public string EngineProgressLabel => EngineState == RelayEngineState.Working
        ? $"{EngineProgress}%"
        : "…";
    public bool IsEngineStateLabelVisible => EngineState != RelayEngineState.Idle;
    public bool HasAddGameValidationMessage => !string.IsNullOrWhiteSpace(AddGameValidationMessage);
    public bool HasFileManagementError => !string.IsNullOrWhiteSpace(FileManagementError);
    public double FinishFlashOpacity => IsFinishFlashVisible ? 1 : 0;
    public bool IsAppearanceCategory => SelectedSettingsCategory == "Wygląd";
    public bool IsAnimationCategory => SelectedSettingsCategory == "Animacje";
    public bool IsLanguageCategory => SelectedSettingsCategory == "Język";
    public bool IsFileManagementCategory => SelectedSettingsCategory == "Zarządzanie plikami";
    public bool IsSecurityCategory => SelectedSettingsCategory == "Bezpieczeństwo";
    public bool IsInformationCategory => SelectedSettingsCategory == "Informacje";
    public bool IsDynamicPushDisabled => !DynamicPushEnabled;
    public bool IsAnimationsDisabled => !AnimationsEnabled;
    public bool IsSoftShadowDisabled => !SoftShadowEnabled;
    public bool IsEngineHaloVisible => IsEngineHovered && DynamicHaloEnabled;
    public double EngineHaloOpacity =>
        EngineState is RelayEngineState.Completed or RelayEngineState.Error && IsFinishFlashVisible
            ? 1
            : IsEngineHaloVisible ? 0.9 : 0;
    public double EngineHaloFillOpacity =>
        IsFinishFlashVisible ? 0.7
        : IsEngineHovered && DynamicHaloEnabled ? 0.6
        : 0;
    public double EngineWidgetSize => IsEngineHovered && DynamicHaloEnabled ? 67.2 : 60;
    public double EngineProgressAngle => EngineProgress * 3.6;
    public double EngineHoloOpacity =>
        EngineState == RelayEngineState.Working && IsEngineHovered && DynamicHaloEnabled ? 0.95 : 0;
    public Bitmap? GameIconPreview
    {
        get
        {
            if (_gameIconPreviewLoaded)
            {
                return _gameIconPreview;
            }

            _gameIconPreviewLoaded = true;
            if (HasGameIconPreview)
            {
                using var stream = File.OpenRead(GameIconPath!);
                _gameIconPreview = new Bitmap(stream);
            }

            return _gameIconPreview;
        }
    }
    public string EngineStateLabel => EngineState switch
    {
        RelayEngineState.Working => "PROCESSING",
        RelayEngineState.Completed => "FINISH",
        RelayEngineState.Error => _engineTitleOverride == "ZAGROŻENIE" ? "THREAT" : "ERROR",
        _ => "IDLE"
    };
    public string EngineTitle => EngineState switch
    {
        RelayEngineState.Working => _engineTitleOverride ?? "Relay Engine",
        RelayEngineState.Completed => _engineTitleOverride ?? "Zakończono",
        RelayEngineState.Error => _engineTitleOverride ?? "Zagrożenie",
        _ => "Relay Engine"
    };
    public string EngineDescription => EngineState switch
    {
        RelayEngineState.Working => _engineDescriptionOverride ?? "Trwa demonstracja postępu.",
        RelayEngineState.Completed => _engineDescriptionOverride ?? "Demonstracja ukończona.",
        RelayEngineState.Error => _engineDescriptionOverride ?? "SHIELD wykrył zagrożenie.",
        _ => "Brak aktywnych zadań. Dwukrotne kliknięcie uruchamia demonstrację postępu."
    };
    public string VirusScanProgressText => HasVirusScanData ? $"{VirusScanProgress}%" : "BRAK DANYCH";
    public IBrush VirusScanRingBrush =>
        !HasVirusScanData
            ? new SolidColorBrush(Color.Parse("#4D5A66"))
            : VirusScanProgress >= 100
            ? new SolidColorBrush(Color.Parse("#009DFF"))
            : VirusScanProgress >= 75
                ? new SolidColorBrush(Color.Parse("#FFC52E"))
                : new SolidColorBrush(Color.Parse("#FF4F58"));
    public bool HasCompatibilityDataOrProgress => HasCompatibilityData || IsCompatibilityVerifying;
    public string CompatibilityProgressText => IsCompatibilityVerifying
        ? $"{CompatibilityVerificationProgress}%"
        : HasCompatibilityData
            ? $"{ModCompatibilityPercent}%"
            : "BRAK DANYCH";
    public string CompatibilityStatusDisplay => IsCompatibilityVerifying
        ? "Weryfikowanie kompatybilności..."
        : ModCompatibilityStatus;
    public double CompatibilityRingValue => IsCompatibilityVerifying
        ? CompatibilityVerificationProgress
        : HasCompatibilityData
            ? ModCompatibilityPercent
            : 0;
    public Color CompatibilityRingColor => IsCompatibilityVerifying
        ? Color.Parse("#009DFF")
        : ParseCompatibilityColor(ModCompatibilityColorHex);
    public IBrush CompatibilityRingBrush => new SolidColorBrush(CompatibilityRingColor);
    public double CompatibilityAlertGlowOpacity => IsCompatibilitySeverePulse ? 0.88 : 0;
    public string CompatibilityAutomationName =>
        $"Mod Compatibility: {CompatibilityProgressText}, {CompatibilityStatusDisplay}";
    private static Color ParseCompatibilityColor(string colorHex) =>
        colorHex.ToUpperInvariant() switch
        {
            "#009DFF" => Color.Parse("#009DFF"),
            "#FFC52E" => Color.Parse("#FFC52E"),
            "#FF4F58" => Color.Parse("#FF4F58"),
            _ => Color.Parse("#4D5A66")
        };

    public IBrush EngineBrush => EngineState switch
    {
        RelayEngineState.Working => new SolidColorBrush(Color.Parse("#55AEFF")),
        RelayEngineState.Completed => new SolidColorBrush(Color.Parse("#55DC85")),
        RelayEngineState.Error => new SolidColorBrush(Color.Parse("#F04F58")),
        _ => new SolidColorBrush(Color.Parse("#B3B6BA"))
    };
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        BeginStartupInitialization();
        var settings = await _settingsStore.LoadAsync(cancellationToken);
        DynamicPushEnabled = settings.DynamicPushEnabled;
        DynamicHaloEnabled = settings.DynamicHaloEnabled;
        SoftShadowEnabled = settings.SoftShadowEnabled;
        AnimationsEnabled = settings.AnimationsEnabled;
        Language = settings.Language;
        var storedGames = await _gameRepository.GetAllAsync(cancellationToken);
        storedGames = await ResolveMissingSteamAppIdsAsync(storedGames, cancellationToken);
        foreach (var game in storedGames)
        {
            var card = new GameCardViewModel(game);
            Games.Add(card);
        }
        await LoadSavedCompatibilityRecordsAsync(storedGames, cancellationToken);
        if (_dependencyNotifications is not null)
            await ApplyDependencyNotificationsAsync(cancellationToken);
        if (_diagnostics is not null)
            await ApplyDiagnosticsNotificationsAsync(cancellationToken);
        if (_modUpdateDetection is not null)
        {
            await _modUpdateDetection.BeginApplicationSessionAsync(cancellationToken);
            await ApplyModUpdateNotificationsAsync(cancellationToken);
        }
        if (_hasBannerHost)
            LoadGameBanners(_bannerCancellationToken);

        if (_modWarehouse is not null && _modRepository is not null)
        {
            _ = MigrateModWarehouseInBackgroundAsync(storedGames, cancellationToken);
        }

        if (_engineDetector is not null)
            _ = RefreshEngineStatusesAsync(storedGames, cancellationToken);
        Task<bool> safeScanRecovery;
        if (_safeScan is null)
        {
            safeScanRecovery = Task.FromResult(true);
        }
        else
        {
            var runningGamesWithPendingRecovery = new List<string>();
            foreach (var game in storedGames)
            {
                if (IsGameProcessRunning(game)
                    && await _safeScan.HasPendingRecoveryAsync(game.Id, cancellationToken))
                {
                    runningGamesWithPendingRecovery.Add(game.Name);
                }
            }

            if (runningGamesWithPendingRecovery.Count > 0)
            {
                const string reason =
                    "Odzyskiwanie Safe Scan wstrzymano, ponieważ gra z nierozstrzygniętą sesją jest uruchomiona. "
                    + "Zamknij grę przed wznowieniem odzyskiwania.";
                await _logger.WriteAsync(
                    "WARN",
                    $"Safe Scan recovery deferred for running games: {string.Join(", ", runningGamesWithPendingRecovery)}.",
                    CancellationToken.None);
                await RunOnUiThreadAsync(() =>
                {
                    var notification = new RelayNotification(
                        "Odzyskiwanie Safe Scan wstrzymane",
                        reason + " Gry: " + string.Join(", ", runningGamesWithPendingRecovery),
                        DateTimeOffset.Now)
                    {
                        VerificationCode = "SafeScanRecovery"
                    };
                    Notifications.Insert(0, notification);
                    LatestNotification = notification;
                });
                safeScanRecovery = Task.FromResult(false);
            }
            else
            {
                safeScanRecovery = RecoverSafeScanAsync(cancellationToken);
            }
        }
        var startupRecovery = RecoverInstallationTransactionsAfterStartupAsync(
            safeScanRecovery,
            cancellationToken);
        if (await startupRecovery)
        {
            await RefreshOpenModCardsAfterStartupRecoveryAsync(cancellationToken);
            CompleteStartupInitialization();
            _ = StartBackgroundVerificationAfterStartupAsync(startupRecovery, cancellationToken);
        }
        else
        {
            SetStartupRecoveryStatus(
                "Odzyskiwanie wymaga uwagi. Operacje zmieniające pliki pozostają wstrzymane.");
        }
    }

    public bool IsStartupRecoveryComplete => _isStartupRecoveryComplete;
    public string StartupRecoveryStatus => _startupRecoveryStatus;
    public bool HasStartupRecoveryStatus => !string.IsNullOrWhiteSpace(_startupRecoveryStatus);
    private string GameOperationBlockedMessage => IsStartupRecoveryComplete
        ? "Inna operacja dla tej gry jest już w toku."
        : "Poczekaj na zakończenie odzyskiwania operacji startowych.";

    public void BeginStartupInitialization()
    {
        _isStartupRecoveryComplete = false;
        SetStartupRecoveryStatus(
            "Sprawdzanie odzyskiwania. Operacje zmieniające pliki są wstrzymane.");
        OnPropertyChanged(nameof(IsStartupRecoveryComplete));
    }

    private void CompleteStartupInitialization()
    {
        _isStartupRecoveryComplete = true;
        OnPropertyChanged(nameof(IsStartupRecoveryComplete));
        SetStartupRecoveryStatus(string.Empty);
    }

    private void SetStartupRecoveryStatus(string status)
    {
        if (_startupRecoveryStatus == status)
            return;

        _startupRecoveryStatus = status;
        OnPropertyChanged(nameof(StartupRecoveryStatus));
        OnPropertyChanged(nameof(HasStartupRecoveryStatus));
    }

    private async Task RefreshOpenModCardsAfterStartupRecoveryAsync(
        CancellationToken cancellationToken)
    {
        if (CurrentPage != RelayPage.ModLibrary
            || SelectedGame is not { } game
            || _modRepository is null)
        {
            return;
        }

        var mods = await _modRepository.GetByGameAsync(game.Id, cancellationToken);
        foreach (var mod in mods.Where(mod => !IsManagedLoaderMod(mod)))
            UpdateModCard(mod);

        await RefreshPreviousVersionRestoreAvailabilityAsync(_allModCards.ToArray());
    }

    private async Task<bool> RecoverInstallationTransactionsAfterStartupAsync(
        Task<bool> safeScanRecovery,
        CancellationToken cancellationToken)
    {
        if (!await safeScanRecovery)
            return false;
        try
        {
            var recoveryCompleted = true;
            if (_modLibraryService is not null)
            {
                var installationResults = await _modLibraryService.RecoverInterruptedInstallsAsync(cancellationToken);
                recoveryCompleted &= installationResults.All(result => result.RollbackCompleted);
                foreach (var result in installationResults)
                {
                    if (!_installRecoveryNotificationKeys.TryAdd(result.TransactionId, 0))
                        continue;

                    await ShowInstallationFailureAsync(
                        result.ModName,
                        result.Description,
                        result.RollbackCompleted,
                        cancellationToken);
                }
            }

            if (_modUpdateApplyService is not null)
            {
                var updateResults = await _modUpdateApplyService.RecoverInterruptedUpdatesAsync(cancellationToken);
                recoveryCompleted &= updateResults.All(result => result.RollbackCompleted);
                foreach (var result in updateResults)
                {
                    if (!_installRecoveryNotificationKeys.TryAdd(result.TransactionId, 0))
                        continue;

                    await ShowInstallationFailureAsync(
                        result.ModName,
                        result.Description,
                        result.RollbackCompleted,
                        cancellationToken,
                        isUpdateFailure: true);
                }
                if (updateResults.Count > 0)
                    await ApplyModUpdateNotificationsAsync(cancellationToken);
            }
            return recoveryCompleted;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            await _logger.WriteAsync(
                "ERROR",
                $"Interrupted installation recovery failed: {exception}",
                CancellationToken.None);
            await ShowInstallationFailureAsync(
                "Odzyskiwanie instalacji",
                $"Relay nie mógł zweryfikować ani bezpiecznie cofnąć przerwanej instalacji. "
                    + $"Przyczyna zgłoszona przez Relay: {exception.Message}",
                rollbackCompleted: false,
                CancellationToken.None);
            return false;
        }
    }

    private async Task<bool> RecoverSafeScanAsync(CancellationToken cancellationToken)
    {
        if (_safeScan is null)
            return true;
        try
        {
            await _safeScan.RecoverInterruptedSessionsAsync(cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            await _logger.WriteAsync(
                "ERROR",
                $"Safe Scan recovery failed: {exception}",
                CancellationToken.None);
            await RunOnUiThreadAsync(() =>
            {
                var notification = new RelayNotification(
                    "Odzyskiwanie Safe Scan",
                    exception.Message,
                    DateTimeOffset.Now)
                {
                    VerificationCode = "SafeScanRecovery"
                };
                Notifications.Insert(0, notification);
                LatestNotification = notification;
            });
            return false;
        }
    }

    private async Task StartBackgroundVerificationAfterStartupAsync(
        Task recoveryTask,
        CancellationToken initializationToken)
    {
        try
        {
            await recoveryTask;
            initializationToken.ThrowIfCancellationRequested();
            if (_backgroundVerification is null || _isBackgroundVerificationStopped)
                return;

            _backgroundVerificationCancellation?.Cancel();
            _backgroundVerificationCancellation?.Dispose();
            var cancellation = new CancellationTokenSource();
            _backgroundVerificationCancellation = cancellation;
            _ = Task.Run(() => RunBackgroundVerificationLoopAsync(cancellation.Token));
        }
        catch (OperationCanceledException) when (initializationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await _logger.WriteAsync(
                "ERROR",
                $"Unable to start background verification: {exception}",
                CancellationToken.None);
        }
    }

    private async Task RunBackgroundVerificationLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var result = await _backgroundVerification!.VerifyAsync(cancellationToken);
                await PublishBackgroundVerificationIssuesAsync(result.Issues, cancellationToken);
                if (_diagnostics is not null)
                    await ApplyDiagnosticsNotificationsAsync(cancellationToken);
                await ApplyBackgroundCompatibilityResultsAsync(result.CompatibilityResults);
                if (_modUpdateDetection is not null)
                    await ApplyModUpdateNotificationsAsync(cancellationToken);
                if (SelectedGame is { } selectedGame
                    && !result.CompatibilityResults.ContainsKey(selectedGame.Id))
                {
                    await LoadSelectedCompatibilityAsync(
                        selectedGame,
                        cancellationToken,
                        flashNewIssue: false);
                }
                if (_dependencyNotifications is not null)
                {
                    var dependencyResult = await _dependencyNotifications.RefreshBackgroundAsync(cancellationToken);
                    await PublishBackgroundVerificationIssuesAsync(dependencyResult.Issues, cancellationToken);
                    await ApplyDependencyNotificationsAsync(cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                await _logger.WriteAsync(
                    "ERROR",
                    $"Background verification run failed: {exception}",
                    CancellationToken.None);
                if (cancellationToken.IsCancellationRequested)
                    return;
                var issue = new BackgroundVerificationIssue
                {
                    GameId = Guid.Empty,
                    GameName = "Relay",
                    Code = "BackgroundVerificationFailed",
                    Path = string.Empty,
                    Description = $"Nie udało się wykonać weryfikacji w tle: {exception.Message}"
                };
                await PublishBackgroundVerificationIssuesAsync([issue], cancellationToken);
            }

            try
            {
                await Task.Delay(TimeSpan.FromMinutes(15), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task PublishBackgroundVerificationIssuesAsync(
        IReadOnlyList<BackgroundVerificationIssue> issues,
        CancellationToken cancellationToken)
    {
        foreach (var issue in issues)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_backgroundVerificationNotificationKeys.TryAdd(issue.Key, 0))
                continue;

            var notification = new RelayNotification(
                "Problem wykryty podczas weryfikacji",
                string.IsNullOrWhiteSpace(issue.BagName)
                    ? $"{issue.GameName}: {issue.Description}"
                    : $"BAG „{issue.BagName}” · {issue.GameName}: {issue.Description}",
                DateTimeOffset.Now,
                issue.ModName ?? string.Empty)
            {
                VerificationGameId = issue.GameId,
                VerificationModId = issue.ModId,
                VerificationCode = issue.Code,
                VerificationPath = issue.Path,
                GameName = issue.GameName,
                BagId = issue.BagId,
                BagName = issue.BagName
            };
            await RunOnUiThreadAsync(() =>
            {
                if (cancellationToken.IsCancellationRequested)
                    return;
                Notifications.Insert(0, notification);
                LatestNotification = notification;
            });
        }
        var bagIssueGameIds = issues
            .Where(issue => issue.BagId.HasValue)
            .Select(issue => issue.GameId)
            .Distinct()
            .ToArray();
        foreach (var gameId in bagIssueGameIds)
        {
            if (SelectedGame?.Id == gameId)
                await RefreshBagCardsAsync(gameId, preserveOrder: true);
        }
    }

    private Task ApplyBackgroundCompatibilityResultsAsync(
        IReadOnlyDictionary<Guid, ModCompatibilityRecord> records) =>
        RunOnUiThreadAsync(() =>
        {
            foreach (var (gameId, record) in records)
                ApplyCompatibilityRecord(gameId, record, flashNewIssue: true);
        });

    private async Task PublishDependencyCheckNotificationsAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        IReadOnlyList<ModDependencyCheckRecord> records,
        CancellationToken cancellationToken,
        Guid? activationModId = null)
    {
        if (_dependencyNotifications is not null)
        {
            IReadOnlyList<DependencyNotification> notifications;
            try
            {
                notifications = await _dependencyNotifications.SynchronizeAsync(
                    game, mods, records, cancellationToken, activationModId, beginLookup: true);
            }
            catch (InvalidOperationException exception) when (
                exception.Message == "Dane zmieniły się przed aktualizacją powiadomień zależności"
                && _modRepository is not null
                && _modLibraryService is not null
                && _modDependencyCheckService is not null)
            {
                await _logger.WriteAsync(
                    "INFO",
                    $"Dependency notification snapshot changed for game {game.Id}; retrying CHECK once.",
                    cancellationToken);
                mods = await _modRepository.GetByGameAsync(game.Id, cancellationToken);
                var staleIdentityModIds = await RefreshModIdentitiesAsync(
                    game, mods, cancellationToken);
                mods = await _modRepository.GetByGameAsync(game.Id, cancellationToken);
                var deployment = await _modLibraryService.VerifyDeploymentStateAsync(
                    game, mods, cancellationToken);
                records = await _modDependencyCheckService.EvaluateAsync(
                    game, mods, deployment, staleIdentityModIds, cancellationToken);
                notifications = await _dependencyNotifications.SynchronizeAsync(
                    game, mods, records, cancellationToken, activationModId, beginLookup: true);
            }
            await ApplyDependencyNotificationsAsync(cancellationToken);
            if (notifications.Any(item => item.GameId == game.Id && item.IsSearchingDependencies))
                ScheduleDependencyEnrichment(game, mods, records, activationModId);
            return;
        }
        var modsById = mods.ToDictionary(mod => mod.Id);
        var activeKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!modsById.TryGetValue(record.SourceModId, out var mod)
                || (!mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase)
                    && mod.Id != activationModId))
                continue;

            var problems = record.Results
                .Where(result => result.IsProblem
                    && (result.AnalysisStatus.IsConclusive()
                        || result.Kind == ModDependencyKind.Analysis
                            && result.AnalysisStatus is (ModDependencyAnalysisStatus.ManifestNotFound
                                or ModDependencyAnalysisStatus.Failed
                                or ModDependencyAnalysisStatus.AnalysisFailed
                                or ModDependencyAnalysisStatus.Partial
                                or ModDependencyAnalysisStatus.Ambiguous)))
                .ToArray();
            var key = $"{game.Id:D}:{mod.Id:D}";
            activeKeys.Add(key);
            if (problems.Length == 0)
            {
                _dependencyCheckNotificationKeys.TryRemove(key, out _);
                continue;
            }

            var details = string.Join(
                Environment.NewLine,
                problems.Select(result =>
                    $"{result.Status}: {result.TargetIdentifier ?? (result.Kind == ModDependencyKind.Analysis ? "Analiza" : result.Kind.ToString())} — {result.Reason}"));
            if (_dependencyCheckNotificationKeys.TryGetValue(key, out var previousDetails)
                && previousDetails == details)
                continue;
            _dependencyCheckNotificationKeys[key] = details;
            var firstProblem = problems[0];
            var now = DateTimeOffset.UtcNow;
            var dependency = new DependencyNotification
            {
                Id = key,
                GameId = game.Id,
                ModId = mod.Id,
                GameName = game.Name,
                ModName = mod.Name,
                Severity = DependencyNotificationSeverity.Unknown,
                Result = firstProblem,
                Results = problems,
                IsActive = true,
                IsRead = false,
                FirstSeenAt = now,
                UpdatedAt = now
            };
            var notification = new RelayNotification(
                "Wynik CHECK",
                $"{game.Name} · {mod.Name}{Environment.NewLine}{details}",
                now,
                mod.Name)
            {
                Dependency = dependency,
                GameName = game.Name,
                TargetModName = firstProblem.TargetModId is { } targetModId
                    ? mods.FirstOrDefault(candidate => candidate.Id == targetModId)?.Name
                    : null,
                VerificationGameId = game.Id,
                VerificationModId = mod.Id,
                VerificationCode = "DependencyCheck"
            };
            await RunOnUiThreadAsync(() =>
            {
                if (cancellationToken.IsCancellationRequested)
                    return;
                Notifications.Insert(0, notification);
                LatestNotification = notification;
            });
        }
        var prefix = $"{game.Id:D}:";
        foreach (var key in _dependencyCheckNotificationKeys.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal) && !activeKeys.Contains(key))
                _dependencyCheckNotificationKeys.TryRemove(key, out _);
        }
    }

    private async Task ApplyDependencyNotificationsAsync(CancellationToken cancellationToken = default)
    {
        if (_dependencyNotifications is null)
            return;
        await _dependencyNotificationRefreshLock.WaitAsync(cancellationToken);
        try
        {
            var notifications = await _dependencyNotifications.GetAllAsync(cancellationToken);
            await RunOnUiThreadAsync(() =>
            {
                var ids = notifications.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
                for (var index = Notifications.Count - 1; index >= 0; index--)
                {
                    var existing = Notifications[index].Dependency;
                    if (existing is not null && !ids.Contains(existing.Id))
                        Notifications.RemoveAt(index);
                }

                foreach (var item in notifications.Reverse())
                {
                    var notification = CreateDependencyNotification(item);
                    var index = -1;
                    for (var candidate = 0; candidate < Notifications.Count; candidate++)
                    {
                        if (Notifications[candidate].Dependency?.Id == item.Id)
                        {
                            index = candidate;
                            break;
                        }
                    }
                    if (index >= 0)
                    {
                        var previous = Notifications[index];
                        Notifications[index] = notification;
                        if (ReferenceEquals(SelectedNotification, previous))
                            SelectedNotification = notification;
                        if (ReferenceEquals(LatestNotification, previous))
                            LatestNotification = notification;
                    }
                    else
                    {
                        Notifications.Insert(0, notification);
                        if (!item.IsRead)
                            LatestNotification = notification;
                    }
                }
            });
        }
        finally
        {
            _dependencyNotificationRefreshLock.Release();
        }
    }

    private async Task ApplyDiagnosticsNotificationsAsync(CancellationToken cancellationToken = default)
    {
        if (_diagnostics is null)
            return;

        var diagnostics = await _diagnostics.GetActiveEventsAsync(cancellationToken);
        var notificationsWithRepairs = new List<(DiagnosticEvent Diagnostic, RelayNotification Notification)>();
        foreach (var item in diagnostics.Reverse())
        {
            SmartRepairPlan? plan = null;
            if (_smartRepair is not null)
            {
                var cacheKey = $"{item.Id}|{item.UpdatedAt:o}|{item.Cause}";
                if (!_smartRepairPlans.TryGetValue(cacheKey, out plan))
                {
                    try
                    {
                        plan = await _smartRepair.PlanAsync(item, cancellationToken);
                        _smartRepairPlans[cacheKey] = plan;
                        if (_smartRepairPlans.Count > 256)
                        {
                            foreach (var staleKey in _smartRepairPlans.Keys.Take(64).ToArray())
                                _smartRepairPlans.TryRemove(staleKey, out _);
                        }
                    }
                    catch (Exception exception)
                    {
                        await _errorHandler.HandleAsync(exception, "SMART REPAIR recommendation");
                    }
                }
            }
            notificationsWithRepairs.Add((item, CreateDiagnosticNotification(item, plan)));
        }
        await RunOnUiThreadAsync(() =>
        {
            var ids = diagnostics.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            for (var index = Notifications.Count - 1; index >= 0; index--)
            {
                var existing = Notifications[index].Diagnostic;
                if (existing is not null && !ids.Contains(existing.Id))
                {
                    var removed = Notifications[index];
                    Notifications.RemoveAt(index);
                    if (ReferenceEquals(SelectedNotification, removed))
                        SelectedNotification = null;
                }
            }

            foreach (var entry in notificationsWithRepairs)
            {
                var item = entry.Diagnostic;
                var notification = entry.Notification;
                var index = -1;
                for (var candidate = 0; candidate < Notifications.Count; candidate++)
                {
                    if (Notifications[candidate].Diagnostic?.Id == item.Id)
                    {
                        index = candidate;
                        break;
                    }
                }
                if (index >= 0)
                {
                    var previous = Notifications[index];
                    Notifications[index] = notification;
                    if (ReferenceEquals(SelectedNotification, previous))
                        SelectedNotification = notification;
                    if (ReferenceEquals(LatestNotification, previous))
                        LatestNotification = notification;
                }
                else
                {
                    Notifications.Insert(0, notification);
                    if (!item.IsRead)
                        LatestNotification = notification;
                }
            }
        });
    }

    private static RelayNotification CreateDiagnosticNotification(
        DiagnosticEvent item,
        SmartRepairPlan? smartRepair = null)
    {
        var message = $"{item.WhatHappened}\nPrzyczyna: {item.Cause}";
        return new RelayNotification(
            item.Kind.ToString(),
            message,
            item.OccurredAt,
            item.ModNames.FirstOrDefault() ?? string.Empty)
        {
            Diagnostic = item,
            SmartRepair = smartRepair,
            IsRead = item.IsRead,
            GameName = item.GameName
        };
    }

    private async Task ApplyModUpdateNotificationsAsync(CancellationToken cancellationToken = default)
    {
        if (_modUpdateDetection is null)
            return;
        await _modUpdateNotificationRefreshLock.WaitAsync(cancellationToken);
        try
        {
            var notifications = await _modUpdateDetection.GetActiveNotificationsAsync(cancellationToken);
            await RunOnUiThreadAsync(() =>
            {
                var ids = notifications.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
                for (var index = Notifications.Count - 1; index >= 0; index--)
                {
                    var existing = Notifications[index].Update;
                    if (existing is not null && !ids.Contains(existing.Id))
                    {
                        var removed = Notifications[index];
                        Notifications.RemoveAt(index);
                        if (ReferenceEquals(SelectedNotification, removed))
                            SelectedNotification = null;
                    }
                }

                foreach (var item in notifications.Reverse())
                {
                    var notification = CreateModUpdateNotification(item);
                    var index = -1;
                    for (var candidate = 0; candidate < Notifications.Count; candidate++)
                    {
                        if (Notifications[candidate].Update?.Id == item.Id)
                        {
                            index = candidate;
                            break;
                        }
                    }

                    if (index >= 0)
                    {
                        var previous = Notifications[index];
                        Notifications[index] = notification;
                        if (ReferenceEquals(SelectedNotification, previous))
                            SelectedNotification = notification;
                        if (ReferenceEquals(LatestNotification, previous))
                            LatestNotification = notification;
                    }
                    else
                    {
                        Notifications.Insert(0, notification);
                        if (!item.IsRead)
                            LatestNotification = notification;
                    }
                }
            });
        }
        finally
        {
            _modUpdateNotificationRefreshLock.Release();
        }
    }

    private static RelayNotification CreateModUpdateNotification(ModUpdateNotification item)
    {
        var title = item.Status == ModUpdateStatus.CheckFailed
            ? "Weryfikacja aktualizacji nieudana"
            : "Dostępna aktualizacja moda";
        var message = item.Status == ModUpdateStatus.CheckFailed
            ? $"{item.ModName}: ostatnio wykryto {item.AvailableVersion}, ale nie udało się potwierdzić bieżącego stanu."
            : $"{item.ModName}: {item.InstalledVersion} → {item.AvailableVersion} ({item.Platform}).";
        return new RelayNotification(title, message, item.UpdatedAt, item.ModName)
        {
            IsRead = item.IsRead,
            Update = item
        };
    }

    private RelayNotification CreateDependencyNotification(DependencyNotification item)
    {
        if (item.Conflict is { } conflict)
        {
            return new RelayNotification(
                "Wykryto konflikt modów",
                conflict.Reason,
                item.UpdatedAt,
                item.ModName)
            {
                IsRead = item.IsRead,
                Dependency = item,
                Conflict = conflict,
                GameName = item.GameName,
                VerificationGameId = item.GameId,
                VerificationModId = item.ModId,
                VerificationCode = "ConflictCheck"
            };
        }
        if (item.LoadOrderIssue is { } issue)
        {
            return new RelayNotification(
                "Wynik kolejności ładowania",
                $"{item.GameName}\n{issue.Reason}",
                item.UpdatedAt)
            {
                IsRead = item.IsRead,
                Dependency = item,
                TargetModName = item.Result?.TargetModId is { } loadOrderTargetModId
                    ? _allModCards.FirstOrDefault(card => card.Id == loadOrderTargetModId)?.Name
                        ?? item.SmartMatches.FirstOrDefault(match => match.IsConfirmed)?.Name
                    : item.SmartMatches.FirstOrDefault(match => match.IsConfirmed)?.Name,
                VerificationGameId = item.GameId,
                VerificationModId = item.ModId,
                VerificationCode = "LoadOrder"
            };
        }

        var result = item.Result
            ?? throw new InvalidDataException("Powiadomienie zależności nie zawiera wyniku ani diagnostyki kolejności.");
        var target = result.TargetIdentifier
            ?? (result.Kind == ModDependencyKind.GameVersion ? "Wersja gry" : "Nie ustalono");
        var findings = item.Results.Where(candidate => candidate.IsProblem).ToArray();
        if (findings.Length == 0)
            findings = [result];
        var summaries = findings
            .Select(candidate =>
            {
                var candidateTarget = candidate.TargetIdentifier
                    ?? (candidate.Kind == ModDependencyKind.GameVersion
                        ? "Wersja gry"
                        : "Nie ustalono");
                var requiredVersion = string.IsNullOrWhiteSpace(candidate.RequiredVersion)
                    ? string.Empty
                    : $" (wymagana wersja: {candidate.RequiredVersion})";
                return $"{RelayNotification.DescribeDependencyStatus(candidate.Status)}: "
                    + $"{candidateTarget}{requiredVersion}.";
            })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var dependencySummary = summaries.Length == 1
            ? $"{RelayNotification.DescribeDependencyStatus(result.Status)}: {target}."
            : string.Join(Environment.NewLine, summaries);
        return new RelayNotification(
            "Wynik CHECK",
            result.Kind == ModDependencyKind.Analysis
                ? $"{item.GameName} · {item.ModName}\n{RelayNotification.DescribeAnalysisStatus(result.AnalysisStatus)}."
                    + (item.IsActive ? " Nie można potwierdzić zależności." : " Analizę zweryfikowano ponownie.")
                : $"{item.GameName} · {item.ModName}\n"
                    + dependencySummary,
            item.UpdatedAt)
        {
            IsRead = item.IsRead,
            Dependency = item,
            TargetModName = result.TargetModId is { } resultTargetModId
                ? _allModCards.FirstOrDefault(card => card.Id == resultTargetModId)?.Name
                    ?? item.SmartMatches.FirstOrDefault(match => match.IsConfirmed)?.Name
                : item.SmartMatches.FirstOrDefault(match => match.IsConfirmed)?.Name,
            VerificationGameId = item.GameId,
            VerificationModId = item.ModId,
            VerificationCode = "DependencyCheck"
        };
    }

    public void StopBackgroundVerification()
    {
        _isBackgroundVerificationStopped = true;
        lock (_dependencyLookupSync)
            foreach (var lookup in _dependencyLookups.Values)
                lookup.Cancel();
        _backgroundVerificationCancellation?.Cancel();
        _backgroundVerificationCancellation?.Dispose();
        _backgroundVerificationCancellation = null;
    }

    private void ScheduleDependencyEnrichment(
        Game game,
        IReadOnlyList<Mod> mods,
        IReadOnlyList<ModDependencyCheckRecord> records,
        Guid? activationModId = null)
    {
        var cancellation = new CancellationTokenSource();
        lock (_dependencyLookupSync)
        {
            if (_isBackgroundVerificationStopped)
            {
                cancellation.Dispose();
                return;
            }
            if (_dependencyLookups.TryGetValue(game.Id, out var previous))
                previous.Cancel();
            _dependencyLookups[game.Id] = cancellation;
        }
        _ = _backgroundTaskRunner is not null
            ? _backgroundTaskRunner.RunAsync(_ => EnrichDependencyNotificationsAsync(game, mods, records, activationModId, cancellation))
            : Task.Run(() => EnrichDependencyNotificationsAsync(game, mods, records, activationModId, cancellation));
    }

    private async Task EnrichDependencyNotificationsAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        IReadOnlyList<ModDependencyCheckRecord> records,
        Guid? activationModId,
        CancellationTokenSource cancellation)
    {
        try
        {
            await _dependencyNotifications!.EnrichAsync(
                game, mods, records, cancellation.Token, activationModId);
            await ApplyDependencyNotificationsAsync(cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            await _logger.WriteAsync("INFO", $"CONNECT dependency lookup cancelled or superseded for game {game.Id}.");
        }
        catch (Exception exception)
        {
            await _logger.WriteAsync("ERROR", $"CONNECT dependency enrichment failed for game {game.Id}: {exception}");
            await RunOnUiThreadAsync(() => AddModOperationNotification(
                "CONNECT · błąd wewnętrzny RELAY",
                game,
                mods.First(mod => mod.Id == (activationModId ?? records.First().SourceModId)),
                $"{exception.GetType().Name}: {exception.Message}",
                []));
            await ApplyDependencyNotificationsAsync();
        }
        finally
        {
            lock (_dependencyLookupSync)
            {
                if (_dependencyLookups.GetValueOrDefault(game.Id) == cancellation)
                    _dependencyLookups.Remove(game.Id);
                cancellation.Dispose();
            }
        }
    }

    private async Task<IReadOnlyList<Game>> ResolveMissingSteamAppIdsAsync(
        IReadOnlyCollection<Game> games,
        CancellationToken cancellationToken)
    {
        var repairedGames = new List<Game>(games.Count);
        foreach (var game in games)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.Equals(game.Platform, "Steam", StringComparison.OrdinalIgnoreCase)
                || !string.IsNullOrWhiteSpace(game.SourceAppId))
            {
                repairedGames.Add(game);
                continue;
            }

            try
            {
                var matches = await _gameCatalog.SearchAsync(game.Name, cancellationToken);
                var match = matches.FirstOrDefault(item =>
                    item.Source.Equals("Steam", StringComparison.OrdinalIgnoreCase)
                    && item.Name.Equals(game.Name, StringComparison.OrdinalIgnoreCase));
                if (match is null
                    || !uint.TryParse(match.Id, out var appId)
                    || appId == 0)
                {
                    repairedGames.Add(game);
                    continue;
                }

                var repaired = game with { SourceAppId = appId.ToString(CultureInfo.InvariantCulture) };
                await _gameRepository.UpsertAsync(repaired, cancellationToken);
                repairedGames.Add(repaired);
                await _logger.WriteAsync(
                    "INFO",
                    $"Resolved Steam artwork AppID {appId} for {game.Name}.",
                    cancellationToken);
            }
            catch (Exception exception) when (
                exception is IOException
                or InvalidDataException
                or HttpRequestException
                or TaskCanceledException
                or UnauthorizedAccessException)
            {
                await _logger.WriteAsync(
                    "WARN",
                    $"Could not resolve Steam artwork AppID for {game.Name}: {exception.Message}",
                    cancellationToken);
                repairedGames.Add(game);
            }
        }
        return repairedGames;
    }

    private async Task MigrateModWarehouseInBackgroundAsync(
        IReadOnlyCollection<Game> games,
        CancellationToken cancellationToken)
    {
        if (_modWarehouse is null || _modRepository is null)
            return;
        try
        {
            var storedMods = new List<Mod>();
            foreach (var game in games)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var gameMods = await _modRepository.GetByGameAsync(game.Id, cancellationToken);
                storedMods.AddRange(gameMods);
                await Task.Yield();
            }
            await MigrateModWarehouseAsync(storedMods, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await _logger.WriteAsync("ERROR", $"Background STORAGE migration failed: {exception}");
        }
    }

    private async Task MigrateModWarehouseAsync(
        IReadOnlyCollection<Mod> mods,
        CancellationToken cancellationToken)
    {
        if (_modWarehouse is null || _modRepository is null)
            return;
        try
        {
            var games = Games.Select(card => card.Model).ToArray();
            var migrated = await Task.Run(
                () => _modWarehouse.MigrateAsync(games, mods, cancellationToken),
                cancellationToken);
            foreach (var mod in mods)
            {
                if (!migrated.TryGetValue(mod.Id, out var archivePath))
                    continue;
                if (_modShieldResults is not null)
                    await _modShieldResults.GetSummaryAsync(mod.GameId, [mod], cancellationToken);
                await _modRepository.UpsertAsync(mod with { ArchivePath = archivePath }, cancellationToken);
            }
            if (SelectedGame is { } selected && _modShieldResults is not null)
                await RunOnUiThreadAsync(() => _ = RefreshModScanAsync(selected.Id));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await _errorHandler.HandleAsync(exception, "Mod warehouse migration", cancellationToken);
        }
    }

    private async Task RefreshEngineStatusesAsync(
        IReadOnlyCollection<Game> storedGames,
        CancellationToken cancellationToken)
    {
        using var gate = new SemaphoreSlim(2, 2);
        var tasks = storedGames.Select(async game =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var detection = await _engineDetector!.DetectAsync(game.InstallPath, cancellationToken);
                var updated = game with
                {
                    EngineName = detection.EngineName,
                    EngineScore = detection.Score,
                    EngineStatus = detection.Status
                };
                if (updated.EngineName != game.EngineName ||
                    updated.EngineScore != game.EngineScore ||
                    updated.EngineStatus != game.EngineStatus)
                {
                    await _gameRepository.UpsertAsync(updated, cancellationToken);
                }

                await RunOnUiThreadAsync(() =>
                {
                    var card = Games.FirstOrDefault(item => item.Id == game.Id);
                    card?.Update(updated);
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                await _errorHandler.HandleAsync(exception, $"Engine status refresh: {game.Name}", cancellationToken);
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);
    }

    public void StartRunningGameMonitor()
    {
        if (CurrentPage != RelayPage.ModLibrary || SelectedGame is null)
        {
            StopRunningGameMonitor();
            return;
        }

        if (_runningGameTimer is not null)
        {
            RefreshRunningGameStates();
            return;
        }

        _runningGameTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(1_500)
        };
        _runningGameTimer.Tick += (_, _) => RefreshRunningGameStates();
        _runningGameTimer.Start();
        RefreshRunningGameStates();
    }

    public void StopRunningGameMonitor()
    {
        CancelRunningGameCheck();
        if (_runningGameTimer is null)
            return;
        _runningGameTimer.Stop();
        _runningGameTimer = null;
        foreach (var mod in ModLibraryItems)
            mod.IsGameRunning = false;
    }

    public void StopModScanMonitor()
    {
        lock (_modScanRefreshLock)
        {
            Interlocked.Increment(ref _modScanRefreshVersion);
            _modScanRefreshCancellation?.Cancel();
        }
        _modScanWatcher?.Dispose();
        _modScanWatcher = null;
        foreach (var watcher in _externalModScanWatchers.Values)
            watcher.Dispose();
        _externalModScanWatchers.Clear();
    }

    private void StartModScanMonitor(GameCardViewModel? game)
    {
        StopModScanMonitor();
        _modScanMonitoringFailed = false;
        HasVirusScanData = false;
        VirusScanProgress = 0;
        VirusScanStatus = "BRAK DANYCH";
        if (game is null || _modShieldResults is null || _modRepository is null)
            return;

        if (_modWarehouse is not null)
        {
            try
            {
                Directory.CreateDirectory(_modWarehouse.ModsDirectory);
                var watcher = new FileSystemWatcher(_modWarehouse.ModsDirectory)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
                        | NotifyFilters.LastWrite | NotifyFilters.Size
                };
                _modScanWatcher = watcher;
                watcher.Changed += (_, _) => _ = QueueModScanRefreshAsync(game.Id, watcher);
                watcher.Created += (_, _) => _ = QueueModScanRefreshAsync(game.Id, watcher);
                watcher.Deleted += (_, _) => _ = QueueModScanRefreshAsync(game.Id, watcher);
                watcher.Renamed += (_, _) => _ = QueueModScanRefreshAsync(game.Id, watcher);
                watcher.Error += (_, e) => _ = OnModWarehouseWatcherErrorAsync(game.Id, watcher, e);
                watcher.EnableRaisingEvents = true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _modScanWatcher?.Dispose();
                _modScanWatcher = null;
                _modScanMonitoringFailed = true;
                VirusScanStatus = "Błąd monitorowania plików";
                _ = _logger.WriteAsync("ERROR", $"Mod scan monitor failure: {exception}");
                return;
            }
        }
        _ = RefreshModScanAsync(game.Id);
    }

    private async Task QueueModScanRefreshAsync(Guid gameId, FileSystemWatcher watcher)
    {
        await RunOnUiThreadAsync(() =>
        {
            if (IsModScanWatcher(watcher) && SelectedGame?.Id == gameId)
                _ = RefreshModScanAsync(gameId, debounce: true);
        });
    }

    private async Task OnModWarehouseWatcherErrorAsync(Guid gameId, FileSystemWatcher watcher, ErrorEventArgs e)
    {
        long version = 0;
        await RunOnUiThreadAsync(() =>
        {
            if (!IsModScanWatcher(watcher))
                return;
            StopModScanMonitor();
            _modScanMonitoringFailed = true;
            version = Interlocked.Read(ref _modScanRefreshVersion);
        });
        if (version != 0)
            await ReportModScanErrorAsync(e.GetException(), "Błąd monitorowania plików", gameId, version);
    }

    private bool IsModScanWatcher(FileSystemWatcher watcher) =>
        ReferenceEquals(_modScanWatcher, watcher) || _externalModScanWatchers.Values.Contains(watcher);

    private void UpdateExternalModScanWatchers(Guid gameId, IReadOnlyList<Mod> mods)
    {
        if (_modWarehouse is null)
            return;
        var root = Path.GetFullPath(_modWarehouse.ModsDirectory);
        var desired = new Dictionary<string, (string Directory, string Filter, bool Recursive)>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var mod in mods)
        {
            if (string.IsNullOrWhiteSpace(mod.ArchivePath))
                continue;
            var archive = Path.GetFullPath(mod.ArchivePath);
            var relative = Path.GetRelativePath(root, archive);
            if (relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !Path.IsPathRooted(relative))
                continue;
            var parent = Path.GetDirectoryName(archive)!;
            if (!Directory.Exists(parent))
            {
                var missing = parent;
                var ancestor = Path.GetDirectoryName(missing);
                while (ancestor is not null && !Directory.Exists(ancestor))
                {
                    missing = ancestor;
                    ancestor = Path.GetDirectoryName(missing);
                }
                if (ancestor is not null)
                    desired["missing:" + missing] = (ancestor, Path.GetFileName(missing), false);
                continue;
            }
            desired["archive:" + archive] = (parent, Path.GetFileName(archive), false);
            desired["work-parent:" + parent] = (parent, "_work", false);
            var work = Path.Combine(parent, "_work");
            if (Directory.Exists(work))
                desired["work:" + work] = (work, "*", true);
        }

        foreach (var key in _externalModScanWatchers.Keys.Except(desired.Keys, StringComparer.OrdinalIgnoreCase).ToArray())
        {
            _externalModScanWatchers[key].Dispose();
            _externalModScanWatchers.Remove(key);
        }
        foreach (var (key, specification) in desired)
        {
            if (_externalModScanWatchers.ContainsKey(key))
                continue;
            var watcher = new FileSystemWatcher(specification.Directory, specification.Filter)
            {
                IncludeSubdirectories = specification.Recursive,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
                    | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            _externalModScanWatchers.Add(key, watcher);
            watcher.Changed += (_, _) => _ = QueueModScanRefreshAsync(gameId, watcher);
            watcher.Created += (_, _) => _ = QueueModScanRefreshAsync(gameId, watcher);
            watcher.Deleted += (_, _) => _ = QueueModScanRefreshAsync(gameId, watcher);
            watcher.Renamed += (_, _) => _ = QueueModScanRefreshAsync(gameId, watcher);
            watcher.Error += (_, e) => _ = OnModWarehouseWatcherErrorAsync(gameId, watcher, e);
            watcher.EnableRaisingEvents = true;
        }
    }

    private async Task ReportModScanErrorAsync(Exception exception, string status, Guid gameId, long version)
    {
        await _logger.WriteAsync("ERROR", $"Mod scan results: {exception}");
        await RunOnUiThreadAsync(() =>
        {
            if (version == Interlocked.Read(ref _modScanRefreshVersion) && SelectedGame?.Id == gameId)
            {
                HasVirusScanData = false;
                VirusScanProgress = 0;
                VirusScanStatus = status;
            }
        });
    }

    private async Task RefreshModScanAsync(Guid gameId, bool debounce = false)
    {
        if (_modScanMonitoringFailed)
            return;
        var game = SelectedGame is { } selected && selected.Id == gameId
            ? selected.Model
            : null;
        var cancellation = new CancellationTokenSource();
        long version;
        lock (_modScanRefreshLock)
        {
            version = Interlocked.Increment(ref _modScanRefreshVersion);
            _modScanRefreshCancellation?.Cancel();
            _modScanRefreshCancellation = cancellation;
        }
        try
        {
            await RunOnUiThreadAsync(() =>
            {
                if (version == Interlocked.Read(ref _modScanRefreshVersion) && SelectedGame?.Id == gameId)
                {
                    HasVirusScanData = false;
                    VirusScanProgress = 0;
                    VirusScanStatus = "Weryfikowanie wyników";
                }
            });
            if (debounce)
                await Task.Delay(250, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            var mods = await Task.Run(
                () => _modRepository!.GetByGameAsync(gameId, cancellation.Token), cancellation.Token);
            if (game is not null)
                await RefreshModIdentitiesAsync(game, mods, cancellation.Token);
            await RunOnUiThreadAsync(() =>
            {
                if (version == Interlocked.Read(ref _modScanRefreshVersion) && SelectedGame?.Id == gameId)
                {
                    try
                    {
                        UpdateExternalModScanWatchers(gameId, mods);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        StopModScanMonitor();
                        _modScanMonitoringFailed = true;
                        HasVirusScanData = false;
                        VirusScanProgress = 0;
                        VirusScanStatus = "Błąd monitorowania plików";
                        _ = _logger.WriteAsync("ERROR", $"Mod scan monitor failure: {exception}");
                    }
                }
            });
            cancellation.Token.ThrowIfCancellationRequested();
            var summary = await Task.Run(
                () => _modShieldResults!.GetSummaryAsync(gameId, mods, cancellation.Token), cancellation.Token);
            await RunOnUiThreadAsync(() =>
            {
                if (version != Interlocked.Read(ref _modScanRefreshVersion)
                    || SelectedGame?.Id != gameId || _safeScanGameId == gameId
                    || _modScanMonitoringFailed)
                    return;
                HasVirusScanData = summary.Percent.HasValue;
                VirusScanProgress = summary.Percent ?? 0;
                VirusScanStatus = summary.Percent is null
                    ? "BRAK DANYCH"
                    : $"Czyste {summary.Clean}/{summary.Total} · Zag. {summary.Threats} · Bł. {summary.Errors} · Brak {summary.Unverified}";
            });
            if (SelectedGame?.Id == gameId)
                await RefreshBagCardsAsync(gameId, preserveOrder: true);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (version == Interlocked.Read(ref _modScanRefreshVersion))
                await ReportModScanErrorAsync(exception, "Błąd odczytu wyników SHIELD", gameId, version);
        }
        finally
        {
            lock (_modScanRefreshLock)
            {
                if (ReferenceEquals(_modScanRefreshCancellation, cancellation))
                    _modScanRefreshCancellation = null;
                cancellation.Dispose();
            }
        }
    }

    private async Task<IReadOnlySet<Guid>> RefreshModIdentitiesAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        CancellationToken cancellationToken)
    {
        if (_modLibraryService is null || _modRepository is null)
            return new HashSet<Guid>();

        var staleIdentityModIds = new HashSet<Guid>();
        foreach (var mod in mods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_modLibraryService.IsIdentityCurrent(mod))
                continue;

            try
            {
                var identity = await _modLibraryService.AnalyzeIdentityAsync(
                    game,
                    mod,
                    cancellationToken);
                var refreshed = mod with { Identity = identity };
                await _modRepository.UpsertAsync(refreshed, cancellationToken);
                if (!_modLibraryService.IsIdentityCurrent(refreshed))
                    staleIdentityModIds.Add(mod.Id);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                staleIdentityModIds.Add(mod.Id);
                await _logger.WriteAsync(
                    "ERROR",
                    $"Mod identity analysis failed for mod {mod.Id} in game {game.Id}: {exception}",
                    cancellationToken);
            }
        }

        return staleIdentityModIds;
    }

    private void RefreshRunningGameStates()
    {
        if (CurrentPage != RelayPage.ModLibrary)
        {
            CancelRunningGameCheck();
            foreach (var mod in ModLibraryItems)
                mod.IsGameRunning = false;
            return;
        }

        var selected = SelectedGame;
        if (selected is null)
        {
            CancelRunningGameCheck();
            foreach (var mod in ModLibraryItems)
                mod.IsGameRunning = false;
            return;
        }

        if (_runningGameCheck is { } active && active.GameId == selected.Id)
            return;

        CancelRunningGameCheck();
        var check = new RunningGameCheck(selected.Id, new CancellationTokenSource());
        _runningGameCheck = check;
        _ = RunRunningGameCheckAsync(selected.Model, check);
    }

    private void CancelRunningGameCheck()
    {
        var check = _runningGameCheck;
        _runningGameCheck = null;
        check?.Cancellation.Cancel();
    }

    private async Task RunRunningGameCheckAsync(Game game, RunningGameCheck check)
    {
        var token = check.Cancellation.Token;
        try
        {
            var isRunning = await IsGameRunningAsync(game, token);
            await RunOnUiThreadAsync(() =>
            {
                if (token.IsCancellationRequested
                    || !ReferenceEquals(_runningGameCheck, check)
                    || SelectedGame?.Id != game.Id)
                {
                    return;
                }

                foreach (var mod in ModLibraryItems)
                    mod.IsGameRunning = isRunning;
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await _logger.WriteAsync("WARN", $"Nie udało się sprawdzić stanu gry: {exception.Message}");
        }
        finally
        {
            await RunOnUiThreadAsync(() =>
            {
                if (ReferenceEquals(_runningGameCheck, check))
                    _runningGameCheck = null;
            });
            check.Cancellation.Dispose();
        }
    }

    private sealed record RunningGameCheck(Guid GameId, CancellationTokenSource Cancellation);

    private Task<bool> IsGameRunningAsync(Game game, CancellationToken cancellationToken) =>
        _runningGameDetector?.IsRunningAsync(game, cancellationToken)
        ?? Task.FromResult(IsGameProcessRunning(game));

    private static bool IsGameProcessRunning(Game game)
    {
        if (!Directory.Exists(game.InstallPath))
            return false;

        var candidateNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(game.ExecutablePath))
            candidateNames.Add(Path.GetFileNameWithoutExtension(game.ExecutablePath));

        try
        {
            foreach (var executable in Directory.EnumerateFiles(
                         game.InstallPath,
                         "*.exe",
                         SearchOption.AllDirectories))
            {
                var name = Path.GetFileNameWithoutExtension(executable);
                if (name.Equals("CrashReportClient", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("crashpad_", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("CrashReporter", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                candidateNames.Add(name);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (candidateNames.Contains(process.ProcessName))
                    return true;

                var modulePath = process.MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(modulePath)
                    && modulePath.StartsWith(game.InstallPath, StringComparison.OrdinalIgnoreCase))
                {
                    var moduleName = Path.GetFileNameWithoutExtension(modulePath);
                    if (candidateNames.Contains(moduleName))
                        return true;
                }
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            finally
            {
                process.Dispose();
            }
        }
        return false;
    }

    public void LoadGameBanners(CancellationToken cancellationToken = default)
    {
        _hasBannerHost = true;
        _bannerCancellationToken = cancellationToken;
        foreach (var card in Games)
        {
            _ = LoadGameIconAsync(card, cancellationToken);
            _ = LoadGameBannerAsync(card, cancellationToken);
        }
    }

    public void StopGameArtwork()
    {
        _artworkCancellation?.Cancel();
        _artworkCancellation?.Dispose();
        _artworkCancellation = null;
        var old = GameArtworkImage;
        GameArtworkImage = null;
        old?.Dispose();
    }

    private void RefreshGameArtwork()
    {
        StopGameArtwork();
        var game = SelectedGame;
        if (!IsModLibraryVisible || game is null || _gameArtwork is null ||
            !string.Equals(game.Model.Platform, "Steam", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(game.Model.SourceAppId))
            return;

        _artworkCancellation = CancellationTokenSource.CreateLinkedTokenSource(_bannerCancellationToken);
        _ = LoadGameArtworkAsync(game, game.Model.SourceAppId, _artworkCancellation.Token);
    }

    private async Task LoadGameArtworkAsync(GameCardViewModel game, string appId, CancellationToken cancellationToken)
    {
        try
        {
            var path = await _gameArtwork!.GetSteamHeroAsync(appId, cancellationToken);
            if (path is null)
                return;
            var bitmap = await Task.Run(() =>
            {
                using var stream = File.OpenRead(path);
                return new Bitmap(stream);
            }, cancellationToken);
            await RunOnUiThreadAsync(() =>
            {
                if (!cancellationToken.IsCancellationRequested && IsModLibraryVisible &&
                    ReferenceEquals(SelectedGame, game) &&
                    string.Equals(game.Model.SourceAppId, appId, StringComparison.Ordinal) &&
                    string.Equals(game.Model.Platform, "Steam", StringComparison.OrdinalIgnoreCase))
                    GameArtworkImage = bitmap;
                else
                    bitmap.Dispose();
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await _errorHandler.HandleAsync(exception, "Load game artwork");
        }
    }

    private async Task LoadGameBannerAsync(GameCardViewModel card, CancellationToken cancellationToken)
    {
        var game = card.Model;
        if (!string.Equals(game.Platform, "Steam", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(game.SourceAppId)
            || !card.TryBeginBannerLoad())
        {
            return;
        }

        try
        {
            var path = await _gameIcons.GetSteamBannerAsync(game.SourceAppId, cancellationToken);
            if (path is null)
            {
                return;
            }

            var bitmap = await Task.Run(() =>
            {
                using var stream = File.OpenRead(path);
                return new Bitmap(stream);
            }, cancellationToken);
            await RunOnUiThreadAsync(() =>
            {
                if (!cancellationToken.IsCancellationRequested && Games.Contains(card) &&
                    string.Equals(card.Model.SourceAppId, game.SourceAppId, StringComparison.Ordinal) &&
                    string.Equals(card.Model.Platform, "Steam", StringComparison.OrdinalIgnoreCase))
                {
                    card.Banner?.Dispose();
                    card.Banner = bitmap;
                }
                else
                {
                    bitmap.Dispose();
                }
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await _errorHandler.HandleAsync(exception, "Load game banner");
        }
    }

    private async Task LoadGameIconAsync(GameCardViewModel card, CancellationToken cancellationToken)
    {
        var iconPath = card.IconPath;
        if (!card.TryBeginIconLoad() || string.IsNullOrWhiteSpace(iconPath) || !File.Exists(iconPath))
            return;

        Bitmap? bitmap = null;
        try
        {
            bitmap = await Task.Run(() =>
            {
                using var stream = File.OpenRead(iconPath);
                return new Bitmap(stream);
            }, cancellationToken);
            await RunOnUiThreadAsync(() =>
            {
                if (!cancellationToken.IsCancellationRequested
                    && Games.Contains(card)
                    && string.Equals(card.IconPath, iconPath, StringComparison.OrdinalIgnoreCase))
                {
                    card.SetIcon(bitmap);
                    bitmap = null;
                }
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await _errorHandler.HandleAsync(exception, "Load game icon");
        }
        finally
        {
            bitmap?.Dispose();
        }
    }

    [RelayCommand]
    private void NavigateToLibrary() =>
        ChangeUiState(() => CurrentPage = RelayPage.GameLibrary);

    [RelayCommand]
    private void NavigateToSettings() =>
        ChangeUiState(() => CurrentPage = RelayPage.Settings);

    [RelayCommand]
    private void OpenAddGameModal()
    {
        AddGameValidationMessage = string.Empty;
        IsGamePathValid = false;
        CancelPendingDetection();
        CancelCatalogSearch();
        ClearCatalogSuggestions();
        CatalogStatus = string.Empty;
        _matchedCatalogGame = null;
        OnPropertyChanged(nameof(IsCatalogGameMatched));
        ChangeUiState(() =>
        {
            _draftId = Guid.NewGuid();
            _editingGameId = null;
            _sourceAppId = null;
            _manualIconSelected = false;
            _manualGameFieldsChanged = false;
            IsDropTargetActive = false;
            SelectedGame = null;
            GameName = string.Empty;
            GameInstallPath = string.Empty;
            GamePlatform = "Nieznana";
            GameExecutablePath = string.Empty;
            GameVersion = string.Empty;
            GameIconPath = null;
            GameDetectionStatus = "Wybierz folder gry lub główny plik EXE.";
            CurrentModal = RelayModal.AddGame;
            IsPlatformDropdownOpen = false;
            SetGameOptions(null);
        });
    }

    [RelayCommand]
    private void OpenAddModModal(GameCardViewModel game)
    {
        ChangeUiState(() =>
        {
            SetGameOptions(null);
            SelectedGame = game;
            ModTargetPath = game.IsGodotEngine
                ? _modLibraryService?.FindGodotModDirectory(game.InstallPath) ?? string.Empty
                : game.IsUnityEngine
                    ? _modLibraryService?.FindUnityModDirectory(game.InstallPath) ?? string.Empty
                    : _modLibraryService?.FindPakDirectory(game.InstallPath) ?? string.Empty;
            _pendingModArchivePaths.Clear();
            ModPreviewItems.Clear();
            OnPropertyChanged(nameof(HasModPreviewItems));
            DropPreviewMessage = "ZIP · RAR · 7Z · PCK — wybór pokazuje podgląd.";
            CurrentModal = RelayModal.AddMod;
            IsPlatformDropdownOpen = false;
        });
    }

    [RelayCommand]
    private async Task OpenBagCreatorAsync()
    {
        if (SelectedGame is null)
            return;
        BagName = string.Empty;
        BagValidationMessage = string.Empty;
        EditingBagId = null;
        SelectedBag = null;
        BagModSelections.Clear();
        var mods = _modRepository is null
            ? []
            : await _modRepository.GetByGameAsync(SelectedGame.Id);
        foreach (var mod in mods.Where(mod => !IsManagedLoaderMod(mod)))
            BagModSelections.Add(new BagModSelectionViewModel(
                mod,
                mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase)));
        foreach (var selection in BagModSelections)
            selection.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(BagModSelectionViewModel.IsActive))
                {
                    OnPropertyChanged(nameof(BagEnabledCount));
                    OnPropertyChanged(nameof(BagDisabledCount));
                }
            };
        OnPropertyChanged(nameof(BagEnabledCount));
        OnPropertyChanged(nameof(BagDisabledCount));
        ChangeUiState(() => CurrentModal = RelayModal.CreateBag);
    }

    [RelayCommand]
    private async Task OpenBagSettingsAsync(BagCardViewModel bag)
    {
        ArgumentNullException.ThrowIfNull(bag);
        if (SelectedGame is null || _modRepository is null)
            return;
        if (bag.IsActive)
        {
            var notification = new RelayNotification(
                "Aktywny BAG jest chroniony",
                "Najpierw bezpiecznie dezaktywuj BAG, a następnie możesz go edytować.",
                DateTimeOffset.UtcNow)
            {
                BagId = bag.Id,
                BagName = bag.Name,
                GameName = SelectedGame.Name
            };
            Notifications.Insert(0, notification);
            LatestNotification = notification;
            return;
        }
        CloseBagOptions(bag);
        EditingBagId = bag.Id;
        SelectedBag = bag;
        BagName = bag.Name;
        BagValidationMessage = string.Empty;
        BagModSelections.Clear();
        var mods = await _modRepository.GetByGameAsync(SelectedGame.Id);
        var savedByModId = bag.Mods.ToDictionary(mod => mod.ModId);
        foreach (var mod in mods.Where(mod => !IsManagedLoaderMod(mod)))
        {
            var saved = savedByModId.TryGetValue(mod.Id, out var entry)
                ? entry
                : null;
            BagModSelections.Add(new BagModSelectionViewModel(
                mod,
                saved?.IsActive
                ?? mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase),
                saved?.SavedVersion));
        }
        foreach (var removed in bag.Mods.Where(entry =>
                     mods.All(mod => mod.Id != entry.ModId)))
        {
            BagModSelections.Add(new BagModSelectionViewModel(
                new Mod
                {
                    Id = removed.ModId,
                    GameId = SelectedGame.Id,
                    Name = removed.SavedName,
                    Version = removed.SavedVersion,
                    Status = removed.IsActive ? "AKTYWNY" : "WYŁĄCZONY"
                },
                removed.IsActive,
                removed.SavedVersion));
        }
        foreach (var selection in BagModSelections)
            selection.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(BagModSelectionViewModel.IsActive))
                {
                    OnPropertyChanged(nameof(BagEnabledCount));
                    OnPropertyChanged(nameof(BagDisabledCount));
                }
            };
        OnPropertyChanged(nameof(BagEnabledCount));
        OnPropertyChanged(nameof(BagDisabledCount));
        ChangeUiState(() => CurrentModal = RelayModal.EditBag);
    }

    [RelayCommand]
    private async Task SaveBagAsync()
    {
        if (SelectedGame is null || _bagService is null)
        {
            BagValidationMessage = "Nie można zapisać BAG-a: brak wybranej gry lub usługi BAG.";
            return;
        }
        if (string.IsNullOrWhiteSpace(BagName))
        {
            BagValidationMessage = "Podaj nazwę BAG-a.";
            return;
        }
        if (BagName.Trim().Length > 100)
        {
            BagValidationMessage = "Nazwa BAG-a może mieć maksymalnie 100 znaków.";
            return;
        }
        BagValidationMessage = string.Empty;
        var selections = BagModSelections.Select(selection =>
            new BagModSelection
            {
                ModId = selection.ModId,
                IsActive = selection.IsActive
            }).ToArray();
        try
        {
            Bag bag;
            if (EditingBagId is { } bagId)
                bag = await _bagService.UpdateAsync(bagId, BagName, selections);
            else
                bag = await _bagService.CreateAsync(SelectedGame.Id, BagName, selections);
            var existing = BagLibraryItems.FirstOrDefault(card => card.Id == bag.Id);
            if (existing is null)
                BagLibraryItems.Insert(0, new BagCardViewModel(bag));
            else
                existing.Update(bag);
            ChangeUiState(CloseModalCore);
        }
        catch (Exception exception)
        {
            BagValidationMessage = "Nie udało się zapisać BAG-a. Sprawdź DIAGNOSTICS przed ponowieniem.";
            await _errorHandler.HandleAsync(exception, "BAGS operation");
        }
    }

    [RelayCommand]
    private void ToggleBagModSelection(BagModSelectionViewModel selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        selection.IsActive = !selection.IsActive;
        OnPropertyChanged(nameof(BagEnabledCount));
        OnPropertyChanged(nameof(BagDisabledCount));
    }

    [RelayCommand]
    private async Task ToggleBagActiveAsync(BagCardViewModel bag)
    {
        if (_bagService is null || SelectedGame is null)
            return;
        if (IsBagSwitchRunning)
            return;

        ArgumentNullException.ThrowIfNull(bag);
        var game = SelectedGame;
        if (!IsStartupRecoveryComplete)
        {
            NotifyBagSwitch(bag, "Operacja wstrzymana", GameOperationBlockedMessage);
            return;
        }

        IsBagSwitchRunning = true;
        var switched = false;
        try
        {
            if (_runningGameDetector is not null
                && await _runningGameDetector.IsRunningAsync(game.Model, CancellationToken.None))
            {
                NotifyBagSwitch(bag, "Nie przełączono BAG-a", "Zamknij uruchomioną grę przed przełączeniem BAG-a.");
                return;
            }
            if (_gameOperations is not null && _gameOperations.IsOperationInProgress(game.Id))
            {
                NotifyBagSwitch(bag, "Nie przełączono BAG-a", "Inna operacja na tej grze trwa właśnie. Poczekaj i spróbuj ponownie.");
                return;
            }

            var wasActive = bag.IsActive;
            var result = wasActive
                ? await _bagService.DeactivateAsync(game.Id)
                : await _bagService.ActivateAsync(game.Id, bag.Id);
            if (!result.Success)
            {
                NotifyBagSwitch(bag, "Nie przełączono BAG-a", BuildBagSwitchFailureMessage(bag, result));
                await RefreshModCardsAfterBagSwitchAsync(game.Id);
                return;
            }

            switched = true;
            await RefreshModCardsAfterBagSwitchAsync(game.Id);
            await RefreshBagCardsAsync(game.Id, preserveOrder: true);
            if (_modShieldResults is not null)
                await RefreshModScanAsync(game.Id);
            await RefreshDependencyResultsAfterOperationAsync(game.Model);
            var warnings = result.Issues.Where(issue => !issue.IsBlocking)
                .Select(issue => issue.Message
                    + (string.IsNullOrWhiteSpace(issue.RecommendedAction) ? "" : " " + issue.RecommendedAction))
                .ToArray();
            if (warnings.Length > 0)
                NotifyBagSwitch(bag, "Ostrzeżenia BAG-a", string.Join(Environment.NewLine, warnings));
        }
        catch (Exception exception)
        {
            NotifyBagSwitch(
                bag,
                switched ? "Błąd odświeżania BAG-a" : "Błąd przełączania BAG-a",
                switched
                    ? "BAG został przełączony, ale nie udało się odświeżyć jego stanu. Sprawdź DIAGNOSTICS."
                    : "Relay nie potwierdził wyniku przełączenia BAG-a. Sprawdź DIAGNOSTICS i stan modów przed ponowieniem.");
            await _errorHandler.HandleAsync(exception, "BAG switch");
        }
        finally
        {
            IsBagSwitchRunning = false;
        }
    }

    private async Task RefreshModCardsAfterBagSwitchAsync(Guid gameId)
    {
        if (_modRepository is null)
            return;
        var mods = await _modRepository.GetByGameAsync(gameId);
        if (SelectedGame?.Id != gameId)
            return;
        foreach (var mod in mods)
            UpdateModCard(mod);
    }

    private void NotifyBagSwitch(BagCardViewModel bag, string title, string message)
    {
        var existing = Notifications.FirstOrDefault(item =>
            item.BagId == bag.Id && item.Title == title && item.Message == message && !item.IsRead);
        if (existing is not null)
        {
            LatestNotification = existing;
            return;
        }
        var notification = new RelayNotification(title, message, DateTimeOffset.UtcNow)
        {
            BagId = bag.Id,
            BagName = bag.Name,
            GameName = SelectedGame?.Id == bag.Model.GameId ? SelectedGame.Name : null
        };
        Notifications.Insert(0, notification);
        LatestNotification = notification;
    }

    private static string BuildBagSwitchFailureMessage(BagCardViewModel bag, BagActivationResult result)
    {
        var blockingIssues = result.Issues.Where(issue => issue.IsBlocking).ToArray();
        var unavailableMods = bag.Model.Mods
            .Where(mod => mod.State is BagModState.Missing or BagModState.Removed or BagModState.Updated)
            .Select(mod => mod.SavedName)
            .ToArray();
        var details = new List<string>();
        if (unavailableMods.Length > 0)
            details.Add("Niedostępne lub zmienione mody: " + string.Join(", ", unavailableMods) + ".");
        details.AddRange(blockingIssues.Select(issue =>
            "- " + DescribeBagProtectionIssue(issue.Kind)
            + (string.IsNullOrWhiteSpace(issue.RecommendedAction)
                ? string.Empty
                : " " + issue.RecommendedAction)));

        var message = details.Count > 0
            ? "BAG nie może zostać przełączony, ponieważ nie udało się potwierdzić wymaganych warunków."
            : "Relay nie potwierdził wyniku przełączenia BAG-a.";
        if (details.Count > 0)
            message += Environment.NewLine + string.Join(Environment.NewLine, details);
        if (result.RollbackCompleted is false)
            message += Environment.NewLine
                + "Nie udało się potwierdzić przywrócenia poprzedniego stanu. Sprawdź DIAGNOSTICS przed dalszymi zmianami.";
        else
            message += Environment.NewLine + "Sprawdź DIAGNOSTICS przed ponowieniem.";
        return message;
    }

    private static string DescribeBagProtectionIssue(BagProtectionIssueKind kind) =>
        kind switch
        {
            BagProtectionIssueKind.Missing => "Brakuje moda zapisanego w BAG-u.",
            BagProtectionIssueKind.Integrity => "Nie udało się potwierdzić integralności plików.",
            BagProtectionIssueKind.Version => "Wersja moda różni się od zapisanej.",
            BagProtectionIssueKind.Shield => "SHIELD nie potwierdził bezpieczeństwa modów.",
            BagProtectionIssueKind.Dependency => "Nie udało się potwierdzić wymaganych warunków modów.",
            BagProtectionIssueKind.Conflict => "Wykryto konflikt w docelowej konfiguracji.",
            BagProtectionIssueKind.LoadOrder => "Nie udało się potwierdzić kolejności ładowania.",
            BagProtectionIssueKind.Compatibility => "Nie udało się potwierdzić zgodności konfiguracji.",
            BagProtectionIssueKind.Operation => "Inna operacja uniemożliwia przełączenie BAG-a.",
            _ => "Nie udało się potwierdzić warunków przełączenia."
        };

    [RelayCommand]
    private void ToggleBagOptions(BagCardViewModel bag)
    {
        ArgumentNullException.ThrowIfNull(bag);
        foreach (var card in BagLibraryItems)
        {
            if (!ReferenceEquals(card, bag))
            {
                card.IsOptionsOpen = false;
                card.IsFocused = false;
                card.FocusBlurRadius = 0;
                card.FocusOpacity = 1;
            }
        }
        bag.IsOptionsOpen = !bag.IsOptionsOpen;
        bag.IsFocused = bag.IsOptionsOpen;
        if (bag.IsOptionsOpen)
        {
            bag.FocusBlurRadius = 0;
            bag.FocusOpacity = 1;
        }
        SelectedBag = bag.IsOptionsOpen ? bag : null;
    }

    public void CloseBagOptions(BagCardViewModel bag)
    {
        ArgumentNullException.ThrowIfNull(bag);
        if (bag.IsOptionsOpen && ReferenceEquals(SelectedBag, bag))
            ToggleBagOptions(bag);
    }

    [RelayCommand]
    private void OpenDeleteBagConfirmation(BagCardViewModel bag)
    {
        ArgumentNullException.ThrowIfNull(bag);
        if (bag.IsActive)
        {
            var notification = new RelayNotification(
                "Aktywny BAG jest chroniony",
                "Najpierw bezpiecznie dezaktywuj BAG, a następnie możesz go usunąć.",
                DateTimeOffset.UtcNow)
            {
                BagId = bag.Id,
                BagName = bag.Name,
                GameName = SelectedGame?.Id == bag.Model.GameId ? SelectedGame.Name : null
            };
            Notifications.Insert(0, notification);
            LatestNotification = notification;
            return;
        }
        CloseBagOptions(bag);
        SelectedBag = bag;
        ChangeUiState(() => CurrentModal = RelayModal.ConfirmDeleteBag);
    }

    [RelayCommand]
    private async Task ConfirmDeleteBagAsync()
    {
        if (SelectedBag is null || _bagService is null)
            return;
        await _bagService.DeleteAsync(SelectedBag.Id);
        if (SelectedGame is not null)
            await RefreshBagCardsAsync(SelectedGame.Id);
        SelectedBag = null;
        ChangeUiState(CloseModalCore);
    }

    private async Task RefreshBagCardsAsync(Guid gameId, bool preserveOrder = false)
    {
        if (_bagService is null)
        {
            BagLibraryItems.Clear();
            return;
        }
        var bags = await _bagService.GetByGameAsync(gameId);
        if (preserveOrder)
        {
            var positions = BagLibraryItems
                .Select((card, index) => (card.Id, index))
                .ToDictionary(item => item.Id, item => item.index);
            bags = bags.OrderBy(bag => positions.TryGetValue(bag.Id, out var index) ? index : int.MaxValue)
                .ToArray();
        }
        for (var index = 0; index < bags.Count; index++)
        {
            var bag = bags[index];
            var existing = BagLibraryItems.FirstOrDefault(card => card.Id == bag.Id);
            if (existing is null)
                BagLibraryItems.Insert(index, new BagCardViewModel(bag));
            else
            {
                existing.Update(bag);
                var previousIndex = BagLibraryItems.IndexOf(existing);
                if (previousIndex != index)
                    BagLibraryItems.Move(previousIndex, index);
            }
        }
        while (BagLibraryItems.Count > bags.Count)
            BagLibraryItems.RemoveAt(BagLibraryItems.Count - 1);
    }

    [RelayCommand]
    private async Task OpenModLibraryAsync(GameCardViewModel game)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (!game.IsUnrealEngine && !game.IsGodotEngine && !game.IsUnityEngine)
            return;

        var isSameGame = SelectedGame?.Id == game.Id;
        if (!isSameGame)
        {
            ModLibraryScrollOffset = default;
            ModSearchText = string.Empty;
        }
        SelectedGame = game;
        _allModCards.Clear();
        ModLibraryItems.Clear();
        if (_modRepository is not null)
        {
            var mods = await _modRepository.GetByGameAsync(game.Id);
            foreach (var mod in mods.Where(mod => !IsManagedLoaderMod(mod)))
            {
                var normalized = mod.Status == "BŁĄD"
                    && !string.IsNullOrWhiteSpace(mod.ArchivePath)
                    && File.Exists(mod.ArchivePath)
                        ? mod with
                        {
                            Status = "NIEZAINSTALOWANY",
                            ErrorMessage = null
                        }
                        : mod;
                if (!ReferenceEquals(normalized, mod))
                    await _modRepository.UpsertAsync(normalized);
                _allModCards.Add(new ModCardViewModel(normalized));
            }
        }
        _ = RefreshPreviousVersionRestoreAvailabilityAsync(_allModCards.ToArray());
        ApplyModSearch();
        await RefreshBagCardsAsync(game.Id);
        RefreshRunningGameStates();
        ChangeUiState(() =>
        {
            SetGameOptions(null);
            CurrentPage = RelayPage.ModLibrary;
        });
        ScheduleExistingConnectDetection(game.Id);
        SchedulePendingConnectDetectionRetries(game.Id, CancellationToken.None);
        ScheduleExistingModUpdateChecks(game.Id);
    }

    [RelayCommand]
    private void CloseModLibrary()
    {
        ChangeUiState(() => CurrentPage = RelayPage.GameLibrary);
    }

    [RelayCommand]
    private void ToggleModOptions(ModCardViewModel modCard)
    {
        ArgumentNullException.ThrowIfNull(modCard);
        var open = !modCard.IsOptionsOpen;
        foreach (var card in ModLibraryItems)
        {
            if (!ReferenceEquals(card, modCard))
            {
                card.IsOptionsOpen = false;
                card.IsFocused = false;
                card.FocusBlurRadius = open ? 5 : 0;
                card.FocusOpacity = open ? 0.38 : 1;
            }
        }
        modCard.IsOptionsOpen = open;
        modCard.IsFocused = open;
        modCard.FocusBlurRadius = 0;
        modCard.FocusOpacity = 1;
        SelectedModCard = open ? modCard : null;
        IsModOptionsOpen = open;
    }

    public void CloseModOptions(ModCardViewModel modCard)
    {
        ArgumentNullException.ThrowIfNull(modCard);
        if (modCard.IsOptionsOpen && ReferenceEquals(SelectedModCard, modCard))
            ToggleModOptions(modCard);
    }

    [RelayCommand]
    private void OpenDeleteModConfirmation(ModCardViewModel modCard)
    {
        ArgumentNullException.ThrowIfNull(modCard);
        CloseModOptions(modCard);
        SelectedModCard = modCard;
        IsRestartModConfirmation = false;
        ChangeUiState(() => CurrentModal = RelayModal.ConfirmDeleteMod);
    }

    [RelayCommand]
    private async Task RestorePreviousModVersionAsync(ModCardViewModel modCard)
    {
        ArgumentNullException.ThrowIfNull(modCard);
        CloseModOptions(modCard);
        if (!IsStartupRecoveryComplete)
        {
            AddModOperationNotification(
                "Operacja wstrzymana",
                SelectedGame?.Model,
                modCard.Model,
                "Poczekaj na zakończenie odzyskiwania operacji startowych.",
                []);
            return;
        }

        if (_modUpdateApplyService is null || _modRepository is null
            || !modCard.HasPreviousVersionToRestore
            || modCard.IsPreviousVersionRestoreRunning)
        {
            return;
        }

        modCard.IsPreviousVersionRestoreRunning = true;
        try
        {
            var game = await ResolveGameForModAsync(modCard.Model.GameId);
            var result = await _modUpdateApplyService.RestorePreviousVersionAsync(
                game.Id,
                modCard.Id);
            if (!result.RollbackCompleted)
            {
                AddModOperationNotification(
                    "Przywrócenie poprzedniej wersji nie powiodło się",
                    game,
                    modCard.Model,
                    result.Description,
                    []);
                return;
            }

            var restored = (await _modRepository!.GetByGameAsync(game.Id))
                .FirstOrDefault(candidate => candidate.Id == modCard.Id);
            if (restored is not null)
                UpdateModCard(restored);

            AddModOperationNotification(
                "Przywrócono poprzednią wersję moda",
                game,
                restored ?? modCard.Model,
                result.Description,
                []);
            await RefreshDependencyResultsAfterOperationAsync(game);
            await RefreshModScanAsync(game.Id);
            await ApplyModUpdateNotificationsAsync();
            await RefreshPreviousVersionRestoreAvailabilityAsync([modCard]);
        }
        catch (Exception exception)
        {
            await _errorHandler.HandleAsync(exception, "Przywracanie poprzedniej wersji moda");
        }
        finally
        {
            modCard.IsPreviousVersionRestoreRunning = false;
        }
    }

    [RelayCommand]
    private void OpenRestartModConfirmation(ModCardViewModel modCard)
    {
        ArgumentNullException.ThrowIfNull(modCard);
        CloseModOptions(modCard);
        SelectedModCard = modCard;
        IsRestartModConfirmation = true;
        CurrentModal = RelayModal.ConfirmDeleteMod;
    }

    [RelayCommand]
    private async Task DeleteSelectedModAsync()
    {
        if (SelectedModCard is null || _modRepository is null)
            return;
        var modCard = SelectedModCard;
        try
        {
            var game = await ResolveGameForModAsync(modCard.Model.GameId);
            if (!TryBeginGameOperation(game.Id, out var operation))
            {
                AddModOperationNotification(
                    "Operacja wstrzymana",
                    game,
                    modCard.Model,
                    GameOperationBlockedMessage,
                    []);
                return;
            }
            using var operationLease = operation;
            var dependents = await GetActiveDependentsAsync(game, modCard.Model, CancellationToken.None);
            if (dependents.Count > 0)
            {
                OpenDependentOperationConfirmation(
                    modCard,
                    DependentModOperation.Delete,
                    dependents);
                AddModOperationNotification(
                    "Wykryto próbę usunięcia wymaganej zależności",
                    game,
                    modCard.Model,
                    "Aktywne mody wymagają tego moda. Oczekiwanie na potwierdzenie wspólnego wyłączenia.",
                    dependents.Select(item => item.Mod.Name));
                return;
            }

            await ExecuteDependentModOperationAsync(
                game,
                modCard,
                DependentModOperation.Delete,
                []);
        }
        catch (Exception exception)
        {
            await _logger.WriteAsync("ERROR", $"Delete mod operation failed for {modCard.Id}: {exception}");
            AddModOperationNotification(
                "Nie udało się usunąć moda",
                SelectedGame?.Model,
                modCard.Model,
                exception.Message,
                []);
            if (SelectedGame is not null)
                await RefreshBagCardsAsync(SelectedGame.Id, preserveOrder: true);
        }
    }

    [RelayCommand]
    private async Task ConfirmSelectedModActionAsync()
    {
        if (_pendingDependentModOperation != DependentModOperation.None)
        {
            await ConfirmDependentModOperationAsync();
            return;
        }

        if (IsRestartModConfirmation)
            await RestartSelectedModAsync();
        else
            await DeleteSelectedModAsync();
    }

    [RelayCommand]
    private async Task RestartSelectedModAsync()
    {
        if (SelectedModCard is null || _modRepository is null)
            return;

        var modCard = SelectedModCard;
        try
        {
            var game = await ResolveGameForModAsync(modCard.Model.GameId);
            if (!TryBeginGameOperation(game.Id, out var operation))
            {
                AddModOperationNotification(
                    "Operacja wstrzymana",
                    game,
                    modCard.Model,
                    GameOperationBlockedMessage,
                    []);
                return;
            }
            using var operationLease = operation;
            var dependents = await GetActiveDependentsAsync(game, modCard.Model, CancellationToken.None);
            if (dependents.Count > 0)
            {
                OpenDependentOperationConfirmation(
                    modCard,
                    DependentModOperation.Restart,
                    dependents);
                AddModOperationNotification(
                    "Wykryto próbę wyłączenia wymaganej zależności",
                    game,
                    modCard.Model,
                    "Restart moda wymaga wyłączenia aktywnych modów zależnych.",
                    dependents.Select(item => item.Mod.Name));
                return;
            }

            await ExecuteDependentModOperationAsync(
                game,
                modCard,
                DependentModOperation.Restart,
                []);
        }
        catch (Exception exception)
        {
            await _logger.WriteAsync("ERROR", $"Restart mod operation failed for {modCard.Id}: {exception}");
            AddModOperationNotification(
                "Nie udało się zrestartować moda",
                SelectedGame?.Model,
                modCard.Model,
                exception.Message,
                []);
        }
    }

    [RelayCommand]
    private void CloseModal()
    {
        if (CurrentModal == RelayModal.ConfirmDeleteMod && IsRestartModConfirmation)
            CloseModalCore();
        else
            ChangeUiState(CloseModalCore);
    }

    private void CloseModalCore()
    {
        CurrentModal = RelayModal.None;
        EditingBagId = null;
        SelectedBag = null;
        BagName = string.Empty;
        BagValidationMessage = string.Empty;
        BagModSelections.Clear();
        ConflictResolutionCandidates.Clear();
        SelectedConflictKeepModId = Guid.Empty;
        ConflictResolutionReason = string.Empty;
        ConflictResolutionRecommendationReason = string.Empty;
        ConflictResolutionPrompt = "Wybierz mod, który pozostanie aktywny:";
        _pendingDependentModOperation = DependentModOperation.None;
        _pendingDependentModIds = [];
        IsDependencyOperationConfirmation = false;
        DependentModsText = string.Empty;
        DependentActionButtonText = "Potwierdź";
        DependentOperationTitle = "Potwierdź operację";
        DependentOperationMessage = string.Empty;
        OnPropertyChanged(nameof(IsDisableModConfirmationOpen));
        OnPropertyChanged(nameof(HasDependentMods));
        IsPlatformDropdownOpen = false;
        IsDropTargetActive = false;
        foreach (var modCard in ModLibraryItems)
        {
            modCard.IsOptionsOpen = false;
            modCard.IsFocused = false;
            modCard.FocusBlurRadius = 0;
            modCard.FocusOpacity = 1;
        }
        IsModOptionsOpen = false;
    }

    private sealed record ActiveDependentMod(Mod Mod, int Depth);
    private sealed record ModRollbackState(Mod Original, bool WasActive, bool WithdrawalSucceeded);
    private sealed class CallbackProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }

    private async Task<Game> ResolveGameForModAsync(Guid gameId)
    {
        if (SelectedGame?.Id == gameId)
            return SelectedGame.Model;

        var game = (await _gameRepository.GetAllAsync())
            .FirstOrDefault(candidate => candidate.Id == gameId);
        return game ?? throw new InvalidOperationException(
            $"Nie znaleziono gry {gameId:D}, do której należy mod.");
    }

    private async Task<IReadOnlyList<ActiveDependentMod>> GetActiveDependentsAsync(
        Game game,
        Mod mod,
        CancellationToken cancellationToken)
    {
        if (_modDependencyGraphService is null
            || _modRepository is null
            || _modLibraryService is null)
            throw new InvalidOperationException(
                "Nie można potwierdzić zależnych modów: usługa grafu, analizy lub repozytorium jest niedostępna.");

        var gameMods = await _modRepository.GetByGameAsync(game.Id, cancellationToken);
        var staleIdentityModIds = await RefreshModIdentitiesAsync(game, gameMods, cancellationToken);
        gameMods = await _modRepository.GetByGameAsync(game.Id, cancellationToken);
        var staleActiveMods = gameMods
            .Where(candidate => staleIdentityModIds.Contains(candidate.Id)
                && candidate.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (staleActiveMods.Length > 0)
        {
            AddModOperationNotification(
                "Niepewne wymagania modów",
                game,
                mod,
                "Nie udało się odświeżyć tożsamości części aktywnych modów; operacja uwzględnia wyłącznie potwierdzone zależności.",
                staleActiveMods.Select(candidate => candidate.Name));
        }

        var traversal = await _modDependencyGraphService.GetDependentsAsync(
            game.Id,
            mod.Id,
            includeIndirect: true,
            includeOptional: false,
            cancellationToken);
        var modsById = gameMods.ToDictionary(candidate => candidate.Id);
        return traversal.Nodes
            .Where(item => item.Node.RelayModId.HasValue
                && item.Node.RelayModId.Value != mod.Id
                && modsById.TryGetValue(item.Node.RelayModId.Value, out var dependent)
                && dependent.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
            .Select(item => new ActiveDependentMod(
                modsById[item.Node.RelayModId!.Value],
                item.Depth))
            .DistinctBy(item => item.Mod.Id)
            .OrderByDescending(item => item.Depth)
            .ThenBy(item => item.Mod.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private void OpenDependentOperationConfirmation(
        ModCardViewModel modCard,
        DependentModOperation operation,
        IReadOnlyList<ActiveDependentMod> dependents)
    {
        SelectedModCard = modCard;
        IsRestartModConfirmation = false;
        _pendingDependentModOperation = operation;
        _pendingDependentModIds = dependents.Select(item => item.Mod.Id).ToArray();
        IsDependencyOperationConfirmation = true;
        DependentModsText = string.Join(
            Environment.NewLine,
            dependents.Select(item => $"- {item.Mod.Name} (poziom {item.Depth})"));
        DependentOperationTitle = operation switch
        {
            DependentModOperation.Disable => "Wyłączyć wymagany mod?",
            DependentModOperation.Delete => "Usunąć wymagany mod?",
            DependentModOperation.Restart => "Zrestartować wymagany mod?",
            _ => "Potwierdź operację"
        };
        DependentOperationMessage = operation switch
        {
            DependentModOperation.Delete =>
                "Aktywne mody wymagają wybranego moda. Zostaną wyłączone, ale nie zostaną usunięte.",
            DependentModOperation.Restart =>
                "Aktywne mody wymagają wybranego moda. Zostaną wyłączone przed restartem.",
            _ =>
                "Aktywne mody wymagają wybranego moda. Zostaną wyłączone razem z nim."
        };
        DependentActionButtonText = operation == DependentModOperation.Delete
            ? "USUŃ I WYŁĄCZ ZALEŻNE"
            : "WYŁĄCZ WSZYSTKIE ZALEŻNE";
        CurrentModal = RelayModal.ConfirmDependentModOperation;
    }

    private async Task ConfirmDependentModOperationAsync()
    {
        if (SelectedModCard is null
            || _pendingDependentModOperation == DependentModOperation.None)
            return;

        var target = SelectedModCard;
        var dependentOperation = _pendingDependentModOperation;
        try
        {
            var game = await ResolveGameForModAsync(target.Model.GameId);
            if (!TryBeginGameOperation(game.Id, out var confirmationLease))
            {
                AddModOperationNotification(
                    "Operacja wstrzymana",
                    game,
                    target.Model,
                    GameOperationBlockedMessage,
                    []);
                return;
            }
            using var confirmedOperationLease = confirmationLease;
            var dependents = await GetActiveDependentsAsync(game, target.Model, CancellationToken.None);
            var confirmedIds = _pendingDependentModIds.ToHashSet();
            if (dependents.Any(item => !confirmedIds.Contains(item.Mod.Id)))
            {
                OpenDependentOperationConfirmation(target, dependentOperation, dependents);
                return;
            }

            await ExecuteDependentModOperationAsync(game, target, dependentOperation, dependents);
        }
        catch (Exception exception)
        {
            await _logger.WriteAsync("ERROR", $"Dependent mod confirmation failed: {exception}");
            AddModOperationNotification(
                "Nie udało się potwierdzić zależności",
                SelectedGame?.Model,
                target.Model,
                exception.Message,
                []);
        }
    }

    private async Task ExecuteDependentModOperationAsync(
        Game game,
        ModCardViewModel target,
        DependentModOperation operation,
        IReadOnlyList<ActiveDependentMod> confirmedDependents)
    {
        if (_modLibraryService is null || _modRepository is null)
            throw new InvalidOperationException("Usługi wdrażania lub repozytorium modów są niedostępne.");

        var targetBefore = target.Model;
        var activeDependents = await GetActiveDependentsAsync(game, targetBefore, CancellationToken.None);
        var confirmedIds = confirmedDependents.Select(item => item.Mod.Id).ToHashSet();
        if (activeDependents.Any(item => !confirmedIds.Contains(item.Mod.Id)))
        {
            OpenDependentOperationConfirmation(target, operation, activeDependents);
            return;
        }

        var disabledMods = new List<ModRollbackState>();
        ModWarehouseDeletion? stagedArchive = null;
        var targetDeleted = false;
        var targetReset = false;
        var archiveCommitted = false;
        string? archiveCleanupWarning = null;
        if (operation == DependentModOperation.Disable)
        {
            EngineState = RelayEngineState.Working;
            EngineProgress = 35;
        }

        try
        {
            foreach (var dependent in activeDependents)
                await DisableAndPersistModAsync(game, dependent.Mod, disabledMods);

            if (operation == DependentModOperation.Delete
                || (operation == DependentModOperation.Disable
                    ? targetBefore.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase)
                    : IsPotentiallyDeployed(targetBefore)))
                await DisableAndPersistModAsync(game, targetBefore, disabledMods);

            if (operation == DependentModOperation.Disable)
            {
                AddModOperationNotification(
                    activeDependents.Count > 0
                        ? "Wyłączono powiązane mody"
                        : "Wyłączono mod",
                    game,
                    targetBefore,
                    "Operacja została zakończona po sprawdzeniu wymaganych zależności.",
                    activeDependents.Select(item => item.Mod.Name));
            }
            else if (operation == DependentModOperation.Restart)
            {
                var reset = target.Model with
                {
                    Status = "NIEZAINSTALOWANY",
                    CopiedFilesJson = null,
                    BackupFilesJson = null,
                    DeploymentFilesJson = null,
                    DeploymentMethod = "Nieznana",
                    ErrorMessage = null
                };
                await _modRepository.UpsertAsync(reset);
                targetReset = true;
                UpdateModCard(reset);
                await InvalidateModUpdateStateAsync(game, target.Model);
                AddModOperationNotification(
                    activeDependents.Count > 0
                        ? "Wyłączono powiązane mody"
                        : "Zrestartowano mod",
                    game,
                    target.Model,
                    "Mod został wyłączony i zresetowany do stanu NIEZAINSTALOWANY.",
                    activeDependents.Select(item => item.Mod.Name));
            }
            else if (operation == DependentModOperation.Delete)
            {
                if (_modWarehouse is null)
                    throw new InvalidOperationException("Magazyn modów jest niedostępny; usunięcie zostało wstrzymane.");

                stagedArchive = _modWarehouse.StageDeleteMod(game, targetBefore);
                if (stagedArchive is null
                    && !string.IsNullOrWhiteSpace(targetBefore.ArchivePath))
                {
                    throw new IOException("Nie udało się zabezpieczyć katalogu archiwum moda; wpis nie został usunięty.");
                }
                if (stagedArchive is not null && !string.IsNullOrWhiteSpace(targetBefore.ArchivePath))
                {
                    var archiveRelativePath = Path.GetRelativePath(stagedArchive.OriginalPath, targetBefore.ArchivePath);
                    if (Path.IsPathRooted(archiveRelativePath)
                        || archiveRelativePath.Equals("..", StringComparison.Ordinal)
                        || archiveRelativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                        || archiveRelativePath.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
                    {
                        throw new IOException("Archiwum moda nie znajduje się w zabezpieczonym katalogu; wpis nie został usunięty.");
                    }
                }

                if (!await _modRepository.DeleteAsync(target.Id))
                    throw new InvalidOperationException("Wpis moda zniknął z repozytorium przed usunięciem.");
                targetDeleted = true;
                await InvalidateModUpdateStateAsync(game, targetBefore);
                if (stagedArchive is not null)
                {
                    var commitResult = _modWarehouse.CommitStagedModDeletion(stagedArchive);
                    archiveCleanupWarning = commitResult.CleanupWarning;
                    archiveCommitted = true;
                }

                _allModCards.RemoveAll(item => item.Id == target.Id);
                ApplyModSearch();
                if (_modShieldResults is not null)
                    _ = RefreshModScanAsync(game.Id);
                AddModOperationNotification(
                    activeDependents.Count > 0
                        ? "Usunięto mod i wyłączono zależne"
                        : "Usunięto mod",
                    game,
                    targetBefore,
                    "Usunięto wyłącznie wybrany mod; zależne mody zostały jedynie wyłączone."
                        + (archiveCleanupWarning is null ? string.Empty : " " + archiveCleanupWarning),
                    activeDependents.Select(item => item.Mod.Name));
            }

            SelectedModCard = null;
            CloseModalCore();
            if (operation == DependentModOperation.Disable)
                await CompleteEngineOperationAsync();
            await RefreshDependencyResultsAfterOperationAsync(game);
        }
        catch (Exception exception)
        {
            if (operation == DependentModOperation.Disable)
                ResetEngineAfterFailure();
            var rollbackErrors = new List<string>();
            if (targetDeleted)
            {
                try
                {
                    await _modRepository.UpsertAsync(targetBefore);
                }
                catch (Exception restoreRecordException)
                {
                    rollbackErrors.Add($"Nie przywrócono wpisu moda: {restoreRecordException.Message}");
                }
            }
            else if (targetReset)
            {
                try
                {
                    await _modRepository.UpsertAsync(targetBefore);
                    UpdateModCard(targetBefore);
                }
                catch (Exception restoreRecordException)
                {
                    rollbackErrors.Add($"Nie przywrócono wpisu moda: {restoreRecordException.Message}");
                }
            }

            if (stagedArchive is not null && !archiveCommitted)
            {
                try
                {
                    _modWarehouse!.RestoreStagedModDeletion(stagedArchive);
                }
                catch (Exception restoreArchiveException)
                {
                    rollbackErrors.Add($"Nie przywrócono archiwum: {restoreArchiveException.Message}");
                }
            }

            foreach (var rollbackState in disabledMods.AsEnumerable().Reverse())
            {
                var mod = rollbackState.Original;
                if (!rollbackState.WasActive)
                {
                    if (rollbackState.WithdrawalSucceeded
                        && (mod.Status.Equals("WYŁĄCZONY", StringComparison.OrdinalIgnoreCase)
                            || mod.Status.Equals("NIEZAINSTALOWANY", StringComparison.OrdinalIgnoreCase)))
                    {
                        try
                        {
                            await _modRepository.UpsertAsync(mod);
                            UpdateModCard(mod);
                        }
                        catch (Exception restoreException)
                        {
                            rollbackErrors.Add($"{mod.Name}: {restoreException.Message}");
                        }
                    }
                    else
                    {
                        rollbackErrors.Add(
                            $"{mod.Name}: poprzedni stan nie był aktywny i nie można bezpiecznie potwierdzić jego odtworzenia.");
                    }
                    continue;
                }

                try
                {
                    var restored = await _modLibraryService.InstallAsync(
                        mod,
                        game.InstallPath,
                        IsManagedLoaderMod(mod) ? null : ModTargetPath,
                        CancellationToken.None);
                    if (!restored.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
                    {
                        rollbackErrors.Add(
                            $"{mod.Name}: {restored.ErrorMessage ?? "nie udało się przywrócić aktywnego wdrożenia."}");
                        continue;
                    }

                    var restoredMod = mod with
                    {
                        Status = restored.Status,
                        CopiedFilesJson = JsonSerializer.Serialize(restored.CopiedFiles),
                        BackupFilesJson = JsonSerializer.Serialize(restored.BackupFiles),
                        DeploymentFilesJson = JsonSerializer.Serialize(restored.DeploymentFiles),
                        DeploymentMethod = restored.DeploymentMethod,
                        ErrorMessage = restored.ErrorMessage
                    };
                    await _modRepository.UpsertAsync(restoredMod);
                    UpdateModCard(restoredMod);
                }
                catch (Exception restoreException)
                {
                    rollbackErrors.Add($"{mod.Name}: {restoreException.Message}");
                }
            }

            var rollbackDescription = rollbackErrors.Count == 0
                ? "Poprzedni stan wdrożeń został przywrócony."
                : "Rollback nie został w pełni potwierdzony: " + string.Join("; ", rollbackErrors);
            await _logger.WriteAsync(
                "ERROR",
                $"Dependency-protected operation failed for {target.Id}; rollback errors: {string.Join("; ", rollbackErrors)}. {exception}");
            AddModOperationNotification(
                "Cofnięto operację z powodu błędu",
                game,
                targetBefore,
                $"{exception.Message} {rollbackDescription}",
                disabledMods.Select(state => state.Original.Name));
            CurrentModal = RelayModal.None;
            SelectedModCard = null;
            _pendingDependentModOperation = DependentModOperation.None;
            _pendingDependentModIds = [];
            IsDependencyOperationConfirmation = false;
            DependentModsText = string.Empty;
            DependentActionButtonText = "Potwierdź";
            OnPropertyChanged(nameof(IsDisableModConfirmationOpen));
            await RefreshDependencyResultsAfterOperationAsync(game);
        }
    }

    private async Task DisableAndPersistModAsync(
        Game game,
        Mod mod,
        IList<ModRollbackState> disabledMods)
    {
        disabledMods.Add(new ModRollbackState(
            mod,
            mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase),
            WithdrawalSucceeded: false));
        var result = await _modLibraryService!.DisableAsync(mod, CancellationToken.None);
        if (!result.Status.Equals("WYŁĄCZONY", StringComparison.OrdinalIgnoreCase))
        {
            var warning = mod with
            {
                Status = result.Status,
                CopiedFilesJson = JsonSerializer.Serialize(result.CopiedFiles),
                BackupFilesJson = JsonSerializer.Serialize(result.BackupFiles),
                DeploymentFilesJson = JsonSerializer.Serialize(result.DeploymentFiles),
                DeploymentMethod = result.DeploymentMethod,
                ErrorMessage = result.ErrorMessage
            };
            await _modRepository!.UpsertAsync(warning);
            UpdateModCard(warning);
            throw new InvalidOperationException(
                $"{mod.Name}: {result.ErrorMessage ?? $"wyłączenie zakończyło się statusem {result.Status}."}");
        }

        disabledMods[^1] = disabledMods[^1] with { WithdrawalSucceeded = true };
        var disabled = mod with
        {
            Status = result.Status,
            CopiedFilesJson = JsonSerializer.Serialize(result.CopiedFiles),
            BackupFilesJson = JsonSerializer.Serialize(result.BackupFiles),
            DeploymentFilesJson = JsonSerializer.Serialize(result.DeploymentFiles),
            DeploymentMethod = result.DeploymentMethod,
            ErrorMessage = result.ErrorMessage
        };
        await _modRepository!.UpsertAsync(disabled);
        UpdateModCard(disabled);
    }

    private void UpdateModCard(Mod mod)
    {
        var card = _allModCards.FirstOrDefault(item => item.Id == mod.Id)
            ?? ModLibraryItems.FirstOrDefault(item => item.Id == mod.Id);
        card?.Update(mod);
        if (SelectedModCard?.Id == mod.Id)
            SelectedModCard.Update(mod);
    }

    private async Task RefreshPreviousVersionRestoreAvailabilityAsync(
        IReadOnlyList<ModCardViewModel> cards)
    {
        if (_modUpdateApplyService is null)
            return;

        foreach (var card in cards)
        {
            try
            {
                var availability = await _modUpdateApplyService.GetPreviousVersionRestoreAvailabilityAsync(
                    card.Model.GameId,
                    card.Id);
                await RunOnUiThreadAsync(() =>
                {
                    if (_allModCards.Contains(card))
                        card.HasPreviousVersionToRestore = availability.IsAvailable;
                });
            }
            catch (Exception exception)
            {
                await _errorHandler.HandleAsync(exception, "Weryfikacja kopii poprzedniej wersji moda");
            }
        }
    }

    private static bool IsPotentiallyDeployed(Mod mod) =>
        !mod.Status.Equals("NIEZAINSTALOWANY", StringComparison.OrdinalIgnoreCase)
        && !mod.Status.Equals("WYŁĄCZONY", StringComparison.OrdinalIgnoreCase);

    private void AddModOperationNotification(
        string title,
        Game? game,
        Mod mod,
        string reason,
        IEnumerable<string> affectedMods,
        bool announceAgain = false)
    {
        var affected = affectedMods.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var list = affected.Length == 0 ? "Brak." : string.Join(", ", affected);
        var message = $"Gra: {game?.Name ?? "Nieznana"}\n"
            + $"Mod: {mod.Name}\n"
            + $"Przyczyna: {reason}\n"
            + $"Podjęte czynności: {title}\n"
            + $"Mody objęte operacją: {list}";
        var existing = Notifications.FirstOrDefault(notification =>
            notification.Dependency is null
            && !notification.IsVirusNotification
            && notification.Title == title
            && notification.ModName == mod.Name
            && notification.Message == message);
        if (existing is not null)
        {
            if (announceAgain && existing.IsRead)
            {
                var index = Notifications.IndexOf(existing);
                var renewed = existing with { IsRead = false };
                Notifications[index] = renewed;
                if (ReferenceEquals(SelectedNotification, existing))
                    SelectedNotification = renewed;
                LatestNotification = renewed;
                return;
            }
            LatestNotification = existing;
            return;
        }

        var notification = new RelayNotification(
            title,
            message,
            DateTimeOffset.UtcNow,
            mod.Name)
        {
            GameName = game?.Name,
            OperationReason = reason,
            OperationAction = title,
            OperationAffectedMods = affected
        };
        Notifications.Insert(0, notification);
        LatestNotification = notification;
    }

    private bool TryBeginGameOperation(Guid gameId, out IDisposable? operation)
    {
        if (!IsStartupRecoveryComplete)
        {
            operation = null;
            return false;
        }

        if (_gameOperations is null)
        {
            operation = null;
            return true;
        }

        return _gameOperations.TryBeginOperation(gameId, out operation);
    }

    private async Task RefreshDependencyResultsAfterOperationAsync(Game game)
    {
        if (_modRepository is null
            || _modLibraryService is null
            || _modDependencyCheckService is null)
        {
            const string reason =
                "Repozytorium modów, analiza tożsamości lub Dependency CHECK są niedostępne.";
            await _logger.WriteAsync(
                "ERROR",
                $"Post-operation synchronization skipped for game {game.Id}: {reason}");
            AddModOperationNotification(
                "Nie udało się zsynchronizować mechanizmów",
                game,
                new Mod { GameId = game.Id, Name = "Wyniki mechanizmów" },
                reason,
                []);
            return;
        }

        try
        {
            if (_safeScan is not null && await _safeScan.HasPendingRecoveryAsync(game.Id))
            {
                const string reason =
                    "CHECK i aktualizacja zależności wstrzymane do czasu wyjaśnienia odzyskiwania Safe Scan.";
                await _logger.WriteAsync(
                    "WARN",
                    $"Post-operation synchronization deferred for game {game.Id}: {reason}");
                AddModOperationNotification(
                    "Weryfikacja mechanizmów wstrzymana",
                    game,
                    new Mod { GameId = game.Id, Name = "Wyniki zależności" },
                    reason,
                    []);
                return;
            }

            var mods = await _modRepository.GetByGameAsync(game.Id);
            var staleIdentityModIds = await RefreshModIdentitiesAsync(game, mods, CancellationToken.None);
            mods = await _modRepository.GetByGameAsync(game.Id);
            var deployment = await _modLibraryService.VerifyDeploymentStateAsync(
                game,
                mods,
                CancellationToken.None);
            var records = await _modDependencyCheckService.CheckAsync(
                game,
                mods,
                deployment,
                staleIdentityModIds,
                CancellationToken.None);
            await PublishDependencyCheckNotificationsAsync(
                game,
                mods,
                records,
                CancellationToken.None);
            ModConflictCheckRecord? conflictRecord = null;
            if (_modConflictCheckService is not null)
            {
                conflictRecord = await _modConflictCheckService.CheckAsync(
                    game,
                    mods,
                    CancellationToken.None);
                if (_dependencyNotifications is not null)
                {
                    await _dependencyNotifications.SynchronizeConflictAsync(
                        game,
                        mods,
                        conflictRecord,
                        CancellationToken.None);
                    await ApplyDependencyNotificationsAsync(CancellationToken.None);
                }
            }
            await RefreshModCompatibilityAsync(
                game,
                mods,
                records,
                staleIdentityModIds,
                CancellationToken.None,
                conflictRecord);
            if (SelectedGame?.Id == game.Id)
                await RefreshBagCardsAsync(game.Id, preserveOrder: true);
        }
        catch (Exception exception)
        {
            await _logger.WriteAsync("ERROR", $"Post-operation dependency CHECK failed for game {game.Id}: {exception}");
            AddModOperationNotification(
                "Nie udało się odświeżyć CHECK",
                game,
                new Mod
                {
                    GameId = game.Id,
                    Name = "Wyniki zależności"
                },
                exception.Message,
                []);
        }
    }

    private async Task InvalidateModUpdateStateAsync(Game game, Mod mod)
    {
        if (_modUpdateDetection is null)
            return;

        try
        {
            await _modUpdateDetection.InvalidateAsync(game.Id, mod.Id);
            await ApplyModUpdateNotificationsAsync();
        }
        catch (Exception exception)
        {
            await _logger.WriteAsync(
                "ERROR",
                $"CONNECT update state could not be invalidated for mod {mod.Id}: {exception}");
            AddModOperationNotification(
                "Nie udało się zsynchronizować CONNECT",
                game,
                mod,
                "Zmiana moda została wykonana, ale rejestr aktualizacji nie został odświeżony. "
                    + "Relay ponowi synchronizację w tle. " + exception.Message,
                []);
        }
    }

    private async Task RefreshModCompatibilityAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        IReadOnlyList<ModDependencyCheckRecord>? dependencyChecks,
        IReadOnlySet<Guid>? staleIdentityModIds,
        CancellationToken cancellationToken,
        ModConflictCheckRecord? conflictCheck = null)
    {
        if (_modCompatibilityService is null)
        {
            FailCompatibilityVerification(game.Id, "Usługa kompatybilności niedostępna");
            return;
        }

        var loadOrder = _modLoadOrderService is null
            ? null
            : await _modLoadOrderService.GetAsync(game.Id, cancellationToken);
        var record = await _modCompatibilityService.RefreshAsync(
            game,
            mods,
            dependencyChecks,
            loadOrder,
            staleIdentityModIds,
            conflictCheck,
            cancellationToken);
        ApplyCompatibilityRecord(game.Id, record, flashNewIssue: true);
    }

    private async Task RefreshModCompatibilityFromStoredChecksAsync(
        Game game,
        CancellationToken cancellationToken)
    {
        if (_modCompatibilityService is null || _modRepository is null)
            return;

        var mods = await _modRepository.GetByGameAsync(game.Id, cancellationToken);
        var checks = _modDependencyCheckService is null
            ? []
            : await _modDependencyCheckService.GetResultsAsync(game.Id, cancellationToken);
        await RefreshModCompatibilityAsync(
            game,
            mods,
            checks,
            staleIdentityModIds: null,
            cancellationToken);
    }

    private async Task LoadSavedCompatibilityRecordsAsync(
        IReadOnlyList<Game> games,
        CancellationToken cancellationToken)
    {
        if (_modCompatibilityService is null || _modRepository is null)
            return;

        foreach (var game in games)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var mods = await _modRepository.GetByGameAsync(game.Id, cancellationToken);
                var record = await _modCompatibilityService.GetCurrentAsync(game, mods, cancellationToken);
                if (record is null)
                    _compatibilityRecords.TryRemove(game.Id, out _);
                else
                    _compatibilityRecords[game.Id] = record;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                await _logger.WriteAsync(
                    "ERROR",
                    $"Unable to restore compatibility result for game {game.Id}: {exception}",
                    cancellationToken);
            }
        }
    }

    private async Task LoadSelectedCompatibilityAsync(
        GameCardViewModel? selectedGame,
        CancellationToken cancellationToken = default,
        bool flashNewIssue = false)
    {
        if (selectedGame is null)
        {
            SetCompatibilityDisplay(null);
            return;
        }

        if (_compatibilityRecords.TryGetValue(selectedGame.Id, out var cached)
            && SelectedGame?.Id == selectedGame.Id)
        {
            SetCompatibilityDisplay(cached);
        }

        if (_modCompatibilityService is null || _modRepository is null)
            return;

        try
        {
            var mods = await _modRepository.GetByGameAsync(selectedGame.Id, cancellationToken);
            var record = await _modCompatibilityService.GetCurrentAsync(
                selectedGame.Model,
                mods,
                cancellationToken);
            await RunOnUiThreadAsync(() =>
            {
                if (SelectedGame?.Id == selectedGame.Id)
                    ApplyCompatibilityRecord(selectedGame.Id, record, flashNewIssue);
                else if (record is not null)
                    _compatibilityRecords[selectedGame.Id] = record;
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            await _logger.WriteAsync(
                "ERROR",
                $"Unable to load compatibility result for game {selectedGame.Id}: {exception}",
                cancellationToken);
            await RunOnUiThreadAsync(() =>
            {
                if (SelectedGame?.Id == selectedGame.Id)
                    SetCompatibilityDisplay(null, "Błąd odczytu wyników");
            });
        }
    }

    private void ApplyCompatibilityRecord(
        Guid gameId,
        ModCompatibilityRecord? record,
        bool flashNewIssue)
    {
        _compatibilityRecords.TryGetValue(gameId, out var previous);
        if (record is null)
            _compatibilityRecords.TryRemove(gameId, out _);
        else
            _compatibilityRecords[gameId] = record;

        if (SelectedGame?.Id == gameId)
            SetCompatibilityDisplay(record);
        if (flashNewIssue
            && SelectedGame?.Id == gameId
            && record?.State == ModCompatibilityState.Incompatible
            && !string.IsNullOrWhiteSpace(record.SevereIssueSignature)
            && !string.Equals(
                previous?.SevereIssueSignature,
                record.SevereIssueSignature,
                StringComparison.Ordinal))
        {
            _ = FlashCompatibilityRingAsync(gameId);
        }
    }

    private void SetCompatibilityDisplay(
        ModCompatibilityRecord? record,
        string fallbackStatus = "BRAK DANYCH")
    {
        IsCompatibilityVerifying = false;
        CompatibilityVerificationProgress = 0;
        HasCompatibilityData = record?.Percent.HasValue == true;
        ModCompatibilityPercent = record?.Percent ?? 0;
        ModCompatibilityColorHex = record?.ColorHex ?? "#4D5A66";
        ModCompatibilityStatus = record?.Status ?? fallbackStatus;
    }

    private async Task FlashCompatibilityRingAsync(Guid gameId)
    {
        var version = Interlocked.Increment(ref _compatibilityPulseVersion);
        for (var pulse = 0; pulse < 3; pulse++)
        {
            if (version != Volatile.Read(ref _compatibilityPulseVersion))
                return;
            await RunOnUiThreadAsync(() =>
            {
                if (SelectedGame?.Id == gameId)
                    IsCompatibilitySeverePulse = true;
            });
            await Task.Delay(TimeSpan.FromMilliseconds(180));
            await RunOnUiThreadAsync(() =>
            {
                if (SelectedGame?.Id == gameId)
                    IsCompatibilitySeverePulse = false;
            });
            await Task.Delay(TimeSpan.FromMilliseconds(140));
        }
    }

    private void BeginCompatibilityVerification(Guid gameId)
    {
        if (SelectedGame?.Id != gameId)
            return;
        CompatibilityVerificationProgress = 0;
        IsCompatibilityVerifying = true;
    }

    private void FailCompatibilityVerification(Guid gameId, string status)
    {
        if (SelectedGame?.Id != gameId)
            return;
        SetCompatibilityDisplay(null, status);
    }

    [RelayCommand]
    private void TogglePlatformDropdown() =>
        ChangeUiState(() => IsPlatformDropdownOpen = !IsPlatformDropdownOpen);

    [RelayCommand]
    private void SelectPlatform(string platform) =>
        ChangeUiState(() =>
        {
            GamePlatform = platform;
            IsPlatformDropdownOpen = false;
        });

    [RelayCommand]
    private void SelectSettingsCategory(string category)
    {
        if (SettingsCategories.Contains(category, StringComparer.Ordinal))
        {
            ChangeUiState(() => SelectedSettingsCategory = category);
        }
    }

    [RelayCommand]
    private async Task ChooseGameFolderAsync()
    {
        var folder = await _filePicker.PickFolderAsync();
        if (!string.IsNullOrWhiteSpace(folder))
        {
            await SetGamePathAsync(folder);
        }
    }

    [RelayCommand]
    private async Task ChooseGameExecutableAsync()
    {
        var executable = await _filePicker.PickGameExecutableAsync();
        if (!string.IsNullOrWhiteSpace(executable))
        {
            await SetGamePathAsync(executable);
        }
    }

    [RelayCommand]
    private async Task ChooseGameIconAsync()
    {
        try
        {
            var imagePath = await _filePicker.PickImageAsync();
            if (string.IsNullOrWhiteSpace(imagePath))
            {
                return;
            }

            GameIconPath = await _gameIcons.ImportImageAsync(_draftId, imagePath);
            _manualIconSelected = true;
            GameDetectionStatus = "Wybrano własną ikonę. Zapis zostanie wykonany razem z grą.";
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or
                                           PlatformNotSupportedException or ArgumentException or UnauthorizedAccessException)
        {
            AddGameValidationMessage = exception.Message;
            await _errorHandler.HandleAsync(exception, "Import game icon");
        }
        catch (Exception exception)
        {
            AddGameValidationMessage = "Nie udało się wybrać lub zaimportować ikony.";
            await _errorHandler.HandleAsync(exception, "Import game icon");
        }
    }

    [RelayCommand]
    private Task DetectGameNowAsync() => DetectGamePathAsync(GameInstallPath);

    public async Task SetGamePathAsync(string path)
    {
        CancelPendingDetection();
        _isApplyingDetection = true;
        try
        {
            GameInstallPath = path;
        }
        finally
        {
            _isApplyingDetection = false;
        }

        AddGameValidationMessage = string.Empty;
        await DetectGamePathAsync(path);
    }

    [RelayCommand]
    private void ToggleGameOptions(GameCardViewModel game)
    {
        ArgumentNullException.ThrowIfNull(game);
        var open = _optionsGameId != game.Id;
        ChangeUiState(() =>
        {
            SelectedGame = game;
            SetGameOptions(open ? game.Id : null);
        });
    }

    [RelayCommand]
    private void CloseGameOptions()
    {
        if (_optionsGameId is null)
        {
            return;
        }

        ChangeUiState(() => SetGameOptions(null));
    }

    [RelayCommand]
    private void OpenEditGameModal(GameCardViewModel game)
    {
        ArgumentNullException.ThrowIfNull(game);
        CancelPendingDetection();
        CancelCatalogSearch();
        ClearCatalogSuggestions();
        _matchedCatalogGame = null;
        OnPropertyChanged(nameof(IsCatalogGameMatched));
        CatalogStatus = string.Empty;
        AddGameValidationMessage = string.Empty;
        ChangeUiState(() =>
        {
            SelectedGame = game;
            _editingGameId = game.Id;
            _draftId = Guid.NewGuid();
            _sourceAppId = game.Model.SourceAppId;
            _manualIconSelected = false;
            _manualGameFieldsChanged = false;
            GameName = game.Name;
            GameInstallPath = game.InstallPath;
            GamePlatform = game.Platform;
            GameExecutablePath = game.ExecutablePath ?? string.Empty;
            GameVersion = game.Version ?? string.Empty;
            GameIconPath = game.IconPath;
            GameDetectionStatus = game.IsLocationMissing
                ? "Lokalizacja gry jest niedostępna. Zmień ścieżkę, aby ją naprawić."
                : "Edytuj dane gry. Zmiany zostaną zapisane w bibliotece Relay.";
            IsPlatformDropdownOpen = false;
            SetGameOptions(null);
            CurrentModal = RelayModal.EditGame;
        });
        OnPropertyChanged(nameof(IsEditingGame));
    }

    [RelayCommand]
    private void OpenDeleteConfirmation(GameCardViewModel game)
    {
        ArgumentNullException.ThrowIfNull(game);
        AddGameValidationMessage = string.Empty;
        ChangeUiState(() =>
        {
            SelectedGame = game;
            SetGameOptions(null);
            CurrentModal = RelayModal.ConfirmDelete;
        });
    }

    [RelayCommand]
    private async Task OpenGameFolderAsync(GameCardViewModel game)
    {
        ArgumentNullException.ThrowIfNull(game);
        try
        {
            await _folderOpener.OpenAsync(game.InstallPath);
            await _logger.WriteAsync("INFO", $"Opened game folder for {game.Name}.");
            CloseGameOptions();
        }
        catch (Exception exception) when (exception is DirectoryNotFoundException or PlatformNotSupportedException or
                                           InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            AddGameValidationMessage = exception.Message;
            await _errorHandler.HandleAsync(exception, "Open game folder");
        }
        catch (Exception exception)
        {
            AddGameValidationMessage = "Nie udało się otworzyć folderu gry.";
            await _errorHandler.HandleAsync(exception, "Open game folder");
        }
    }

    [RelayCommand]
    private async Task DeleteSelectedGameAsync()
    {
        if (SelectedGame is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var game = SelectedGame;
            if (!await _gameRepository.DeleteAsync(game.Id))
            {
                throw new InvalidOperationException("Gra nie znajduje się już w bibliotece Relay.");
            }

            Games.Remove(game);
            game.Banner?.Dispose();
            game.Banner = null;
            RemoveGameFromHistory(game.Id);
            await _logger.WriteAsync("INFO", $"Removed {game.Name} from the Relay library.");
            ChangeUiState(() =>
            {
                CurrentModal = RelayModal.None;
                SelectedGame = null;
                SetGameOptions(null);
            });
        }
        catch (Exception exception)
        {
            AddGameValidationMessage = exception.Message;
            await _errorHandler.HandleAsync(exception, "Remove game from library");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task AddGameAsync()
    {
        if (IsBusy)
        {
            return;
        }

        CancelPendingDetection();
        var requestedPath = GameInstallPath.Trim();
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            AddGameValidationMessage = "Wybierz istniejący folder gry lub główny plik EXE.";
            return;
        }

        IsBusy = true;
        try
        {
            var name = GameName.Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new InvalidOperationException("Podaj nazwę gry lub wybierz wynik z katalogu.");
            }

            SetEngineStage("Validating Path", "Sprawdzam dostępność folderu gry.");
            var installPath = await ValidateGameFolderAsync(requestedPath);

            var editingId = _editingGameId;
            var id = editingId ?? Guid.NewGuid();
            if (await _gameRepository.IsInstallPathInUseAsync(installPath, editingId))
            {
                throw new InvalidOperationException("Ta lokalizacja jest już dodana do biblioteki Relay.");
            }

            SetEngineStage("Fetching Icon", "Sprawdzam oficjalną grafikę katalogu.");
            var iconPath = GameIconPath;
            if (string.IsNullOrWhiteSpace(iconPath) || !File.Exists(iconPath))
            {
                var iconDetection = new GameDetectionResult
                {
                    InstallPath = installPath,
                    SuggestedName = name,
                    Platform = GamePlatform,
                    SourceAppId = _sourceAppId
                };
                iconPath = _manualIconSelected
                    ? null
                    : await _gameIcons.SaveBestIconAsync(id, iconDetection);
            }

            SetEngineStage("Saving Game", "Zapisuję wpis gry do biblioteki SQLite.");
            EngineDetectionResult? engineDetection = _engineDetector is null
                ? null
                : await _engineDetector.DetectAsync(installPath, CancellationToken.None);
            var game = new Game
            {
                Id = id,
                Name = name,
                InstallPath = installPath,
                Platform = GamePlatform,
                IconPath = iconPath,
                Version = string.IsNullOrWhiteSpace(GameVersion) ? null : GameVersion.Trim(),
                ExecutablePath = !string.IsNullOrWhiteSpace(GameExecutablePath) && File.Exists(GameExecutablePath)
                    ? Path.GetFullPath(GameExecutablePath)
                    : null,
                SourceAppId = _sourceAppId,
                ProfileId = engineDetection?.Status == "GE"
                    ? GodotGameProfiles.Resolve(GameName.Trim(), _sourceAppId, engineDetection.EngineName).Id
                    : SelectedGame?.Model.ProfileId,
                EngineName = engineDetection?.EngineName ?? "Nieznany",
                EngineScore = engineDetection?.Score ?? 0,
                EngineStatus = engineDetection?.Status ?? "NK",
                AddedAt = editingId is null ? DateTimeOffset.UtcNow : SelectedGame?.Model.AddedAt ?? DateTimeOffset.UtcNow
            };
            if (_gameBackups is not null)
                await _gameBackups.EnsureGameFolderAsync(game);
            await _gameRepository.UpsertAsync(game);
            _modWarehouse?.EnsureGameFolder(game);
            var card = Games.FirstOrDefault(item => item.Id == game.Id);
            if (card is null)
            {
                card = new GameCardViewModel(game);
                Games.Add(card);
            }
            else
            {
                card.Update(game);
            }
            _ = LoadGameIconAsync(card, _bannerCancellationToken);
            _ = LoadGameBannerAsync(card, _bannerCancellationToken);

            await _logger.WriteAsync("INFO", $"Saved game {game.Name} to the Relay library.");
            AddGameValidationMessage = string.Empty;
            GameDetectionStatus = "Poprawna lokalizacja gry.";
            IsGamePathValid = true;
            ChangeUiState(() =>
            {
                SetGameOptions(null);
                CurrentModal = RelayModal.None;
            });
            await CompleteEngineOperationAsync();
        }
        catch (Exception exception) when (exception is DirectoryNotFoundException or FileNotFoundException or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            AddGameValidationMessage = exception.Message;
            IsGamePathValid = false;
            ResetEngineAfterFailure();
        }
        catch (Exception exception)
        {
            AddGameValidationMessage = "Nie udało się zapisać gry. Szczegóły zapisano w logu Relay.";
            ResetEngineAfterFailure();
            await _errorHandler.HandleAsync(exception, "Save game to library");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task DetectGamePathAsync(string? path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            GameDetectionStatus = "Wybierz folder instalacji gry.";
            return;
        }

        IsDetectingGame = true;
        AddGameValidationMessage = string.Empty;
        SetEngineStage("Validating Path", "Sprawdzam dostępność folderu gry.");
        try
        {
            var installPath = await ValidateGameFolderAsync(path, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.Equals(GameInstallPath, path, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (await _gameRepository.IsInstallPathInUseAsync(installPath, _editingGameId, cancellationToken))
            {
                throw new InvalidOperationException("Ta lokalizacja jest już dodana do biblioteki Relay.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            GameDetectionStatus = "Poprawna lokalizacja gry.";
            IsGamePathValid = true;
            await CompleteEngineOperationAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!IsBusy)
            {
                ResetEngineAfterFailure();
            }
        }
        catch (Exception exception) when (exception is DirectoryNotFoundException or InvalidDataException or ArgumentException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            AddGameValidationMessage = exception.Message;
            IsGamePathValid = false;
            GameDetectionStatus = "Nie udało się potwierdzić lokalizacji.";
            ResetEngineAfterFailure();
        }
        catch (Exception exception)
        {
            GameDetectionStatus = "Nie udało się wykryć gry. Szczegóły zapisano w logu Relay.";
            AddGameValidationMessage = GameDetectionStatus;
            ResetEngineAfterFailure();
            await _errorHandler.HandleAsync(exception, "Detect game");
        }
        finally
        {
            IsDetectingGame = false;
        }
    }

    private static Task<string> ValidateGameFolderAsync(string path, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folder = Path.GetFullPath(path.Trim());
            if (!Directory.Exists(folder))
            {
                throw new DirectoryNotFoundException($"Nie znaleziono folderu gry: {folder}");
            }

            using var entries = Directory.EnumerateFileSystemEntries(folder).GetEnumerator();
            _ = entries.MoveNext();
            cancellationToken.ThrowIfCancellationRequested();
            return folder;
        }, cancellationToken);

    private void ScheduleGameDetection(string path)
    {
        CancelPendingDetection();
        var cancellation = new CancellationTokenSource();
        _pathDetectionCancellation = cancellation;
        _ = DetectAfterDelayAsync(path, cancellation);
    }

    private async Task DetectAfterDelayAsync(string path, CancellationTokenSource cancellation)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(450), cancellation.Token);
            await DetectGamePathAsync(path, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_pathDetectionCancellation, cancellation))
            {
                _pathDetectionCancellation = null;
            }

            cancellation.Dispose();
        }
    }

    private void CancelPendingDetection()
    {
        var cancellation = _pathDetectionCancellation;
        _pathDetectionCancellation = null;
        cancellation?.Cancel();
    }

    private void SetGameOptions(Guid? gameId)
    {
        _optionsGameId = gameId;
        foreach (var game in Games)
        {
            game.IsOptionsOpen = game.Id == gameId;
            game.IsFocusCard = game.Id == gameId && gameId.HasValue;
            game.FocusBlurRadius = gameId.HasValue && game.Id != gameId ? 5 : 0;
            game.FocusOpacity = gameId.HasValue && game.Id != gameId ? 0.38 : 1;
        }

        OnPropertyChanged(nameof(IsGameOptionsOpen));
        OnPropertyChanged(nameof(LibraryMenuBlurRadius));
        OnPropertyChanged(nameof(AmbientBlurRadius));
        OnPropertyChanged(nameof(LibraryMenuOpacity));
        UpdateCurrentHistoryState();
    }

    private void RemoveGameFromHistory(Guid gameId)
    {
        for (var index = 0; index < _history.Count; index++)
        {
            var state = _history[index];
            if (state.SelectedGameId != gameId &&
                state.OptionsGameId != gameId &&
                state.EditingGameId != gameId)
            {
                continue;
            }

            _history[index] = state with
            {
                Modal = state.Modal is RelayModal.AddMod or RelayModal.EditGame or RelayModal.ConfirmDelete
                    ? RelayModal.None
                    : state.Modal,
                SelectedGameId = state.SelectedGameId == gameId ? null : state.SelectedGameId,
                OptionsGameId = state.OptionsGameId == gameId ? null : state.OptionsGameId,
                EditingGameId = state.EditingGameId == gameId ? null : state.EditingGameId
            };
        }
    }

    private void SetEngineStage(string title, string description)
    {
        _engineTitleOverride = title;
        _engineDescriptionOverride = description;
        EngineState = RelayEngineState.Working;
        EngineProgress = 0;
        IsFinishFlashVisible = false;
        CheckRevealProgress = 0;
        OnPropertyChanged(nameof(EngineTitle));
        OnPropertyChanged(nameof(EngineDescription));
        OnPropertyChanged(nameof(EngineProgressLabel));
    }

    private async Task CompleteEngineOperationAsync(
        CancellationToken cancellationToken = default,
        string? completedTitle = null)
    {
        EngineProgress = 100;
        _engineTitleOverride = completedTitle ?? "Zakończono";
        _engineDescriptionOverride = "Operacje Relay zakończone poprawnie.";
        EngineState = RelayEngineState.Completed;
        IsFinishFlashVisible = true;
        CheckRevealProgress = 0;
        OnPropertyChanged(nameof(EngineTitle));
        OnPropertyChanged(nameof(EngineDescription));
        await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        IsFinishFlashVisible = false;
        CheckRevealProgress = 1;
        await Task.Delay(TimeSpan.FromMilliseconds(900), cancellationToken);
        CheckRevealProgress = 0;
        EngineProgress = 0;
        _engineTitleOverride = null;
        _engineDescriptionOverride = null;
        EngineState = RelayEngineState.Idle;
        OnPropertyChanged(nameof(EngineTitle));
        OnPropertyChanged(nameof(EngineDescription));
    }

    private void ResetEngineAfterFailure()
    {
        EngineProgress = 0;
        CheckRevealProgress = 0;
        IsFinishFlashVisible = false;
        _engineTitleOverride = null;
        _engineDescriptionOverride = null;
        EngineState = RelayEngineState.Idle;
        OnPropertyChanged(nameof(EngineTitle));
        OnPropertyChanged(nameof(EngineDescription));
    }

    private async Task RunOnUiThreadAsync(Action action)
    {
        if (!_isAvaloniaUiAvailable || Dispatcher.UIThread.CheckAccess())
        {
            action();
            return;
        }
        await Dispatcher.UIThread.InvokeAsync(action);
    }

    public async Task ShowShieldThreatAsync(
        string message,
        RelayShieldScanResult? scan = null,
        string modName = "",
        CancellationToken cancellationToken = default,
        string? gameName = null)
    {
        var title = "SHIELD wykrył zagrożenie";
        var threatNames = scan is null
            ? "Nie podano nazwy zagrożenia"
            : scan.DetectedThreats.Count > 0
                ? string.Join(", ", scan.DetectedThreats)
                : "Nie podano nazwy zagrożenia";
        var notification = new RelayNotification(
            title,
            message,
            DateTimeOffset.Now,
            string.IsNullOrWhiteSpace(modName) ? "Nie podano nazwy moda" : modName,
            scan?.Severity ?? "Nie podano przez Defendera",
            scan?.DefenderAction ?? "Nie podano w komunikacie Defendera",
            scan?.Reason ?? "Nie podano w komunikacie Defendera",
            threatNames,
            scan?.TargetName ?? "",
            scan?.Sha256 ?? "",
            scan?.ThreatCount ?? 0,
            scan?.WasQuarantined == true,
            IsVirusNotification: true)
        {
            GameName = gameName
        };
        await RunOnUiThreadAsync(() =>
        {
            EngineProgress = 100;
            CheckRevealProgress = 0;
            _engineTitleOverride = "ZAGROŻENIE";
            _engineDescriptionOverride = message;
            EngineState = RelayEngineState.Error;
            LatestNotification = notification;
            Notifications.Insert(0, notification);
            OnPropertyChanged(nameof(EngineTitle));
            OnPropertyChanged(nameof(EngineDescription));
        });

        for (var flash = 0; _isAvaloniaUiAvailable && flash < 3; flash++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await RunOnUiThreadAsync(() => IsFinishFlashVisible = true);
            await Task.Delay(220, cancellationToken);
            await RunOnUiThreadAsync(() => IsFinishFlashVisible = false);
            await Task.Delay(180, cancellationToken);
        }

        await RunOnUiThreadAsync(() =>
        {
            IsFinishFlashVisible = true;
            EngineState = RelayEngineState.Error;
            OnPropertyChanged(nameof(EngineHaloOpacity));
            OnPropertyChanged(nameof(EngineHaloFillOpacity));
        });
    }

    private async Task ShowInstallationFailureAsync(
        string modName,
        string message,
        bool? rollbackCompleted,
        CancellationToken cancellationToken,
        bool isUpdateFailure = false,
        string? gameName = null)
    {
        var rollbackStatus = rollbackCompleted switch
        {
            true => "Rollback zakończony; poprzedni stan plików przywrócono.",
            false => "Rollback zablokowany lub nieukończony; pliki wymagają ręcznej kontroli.",
            _ => "Nie potwierdzono rollbacku; sprawdź stan gry i plików."
        };
        var notification = new RelayNotification(
            isUpdateFailure ? "BŁĄD AKTUALIZACJI" : "BŁĄD INSTALACJI",
            message,
            DateTimeOffset.Now,
            string.IsNullOrWhiteSpace(modName) ? "Nieznany mod" : modName,
            DefenderAction: rollbackStatus,
            Reason: message)
        {
            IsInstallationFailure = !isUpdateFailure,
            IsUpdateFailure = isUpdateFailure,
            GameName = gameName
        };
        await RunOnUiThreadAsync(() =>
        {
            EngineProgress = 100;
            CheckRevealProgress = 0;
            _engineTitleOverride = "BŁĄD INSTALACJI";
            _engineDescriptionOverride = message;
            EngineState = RelayEngineState.Error;
            LatestNotification = notification;
            Notifications.Insert(0, notification);
            OnPropertyChanged(nameof(EngineTitle));
            OnPropertyChanged(nameof(EngineDescription));
        });

        if (_diagnostics is not null)
        {
            var affectedMod = string.IsNullOrWhiteSpace(modName) ? "Nieznany mod" : modName;
            var kind = isUpdateFailure
                ? DiagnosticProblemKind.UpdateFailure
                : DiagnosticProblemKind.InstallationFailure;
            await _diagnostics.RecordEventAsync(new DiagnosticEvent
            {
                Id = string.Empty,
                Kind = kind,
                GameName = gameName ?? "Nieznana gra",
                ModNames = [affectedMod],
                Source = isUpdateFailure ? "UPDATE CENTER" : "FAST INSTALL",
                WhatHappened = isUpdateFailure
                    ? $"Nie udało się zaktualizować moda „{affectedMod}”."
                    : $"Nie udało się zainstalować moda „{affectedMod}”.",
                Cause = "Operacja zgłosiła błąd; jego niezależnej przyczyny źródłowej nie potwierdzono.",
                Confidence = DiagnosticCauseConfidence.Unknown,
                Consequences = rollbackCompleted switch
                {
                    true => "Operacja została cofnięta do poprzedniego stanu według wyniku Relay.",
                    false => "Rollback nie został potwierdzony; stan plików może wymagać ręcznej kontroli.",
                    _ => "Nie potwierdzono, czy poprzedni stan plików został odtworzony."
                },
                Evidence =
                [
                    new DiagnosticEvidence
                    {
                        Source = isUpdateFailure ? "UPDATE CENTER" : "FAST INSTALL",
                        Description = "Komunikat błędu i wynik rollbacku z operacji Relay.",
                        TechnicalDetails = message
                    }
                ],
                PossibleSolutions =
                [
                    "Sprawdź szczegóły błędu oraz stan wdrożenia w FILE REGISTRY.",
                    rollbackCompleted == false
                        ? "Nie ponawiaj operacji, dopóki zweryfikowany BACKUP/ROLLBACK nie potwierdzi bezpiecznego stanu."
                        : "Ponów operację dopiero po wyjaśnieniu przyczyny; Relay nie naprawia plików automatycznie."
                ],
                IsRecoverable = rollbackCompleted == true,
                TechnicalDetails = message
            }, cancellationToken);

            if (rollbackCompleted == false)
            {
                await _diagnostics.RecordEventAsync(new DiagnosticEvent
                {
                    Id = string.Empty,
                    Kind = DiagnosticProblemKind.RollbackFailure,
                    GameName = gameName ?? "Nieznana gra",
                    ModNames = [affectedMod],
                    Source = isUpdateFailure ? "UPDATE CENTER / ROLLBACK" : "FAST INSTALL / ROLLBACK",
                    WhatHappened = $"Nie potwierdzono pełnego rollbacku dla moda „{affectedMod}”.",
                    Cause = "Operacja nie potwierdziła bezpiecznego przywrócenia poprzedniego stanu.",
                    Confidence = DiagnosticCauseConfidence.Confirmed,
                    Consequences = "Nieznana lub zmodyfikowana zawartość może pozostać; dalsze operacje mogą ją nadpisać.",
                    PossibleSolutions = ["Zatrzymaj kolejne operacje i sprawdź transakcję oraz zweryfikowane kopie BACKUP."],
                    IsRecoverable = false,
                    TechnicalDetails = message
                }, cancellationToken);
            }

            await ApplyDiagnosticsNotificationsAsync(cancellationToken);
        }

        for (var flash = 0; _isAvaloniaUiAvailable && flash < 3; flash++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await RunOnUiThreadAsync(() => IsFinishFlashVisible = true);
            await Task.Delay(220, cancellationToken);
            await RunOnUiThreadAsync(() => IsFinishFlashVisible = false);
            await Task.Delay(180, cancellationToken);
        }

        await RunOnUiThreadAsync(() =>
        {
            IsFinishFlashVisible = true;
            EngineState = RelayEngineState.Error;
            OnPropertyChanged(nameof(EngineHaloOpacity));
            OnPropertyChanged(nameof(EngineHaloFillOpacity));
        });
    }

    [RelayCommand]
    private Task OpenDatabaseFolderAsync() =>
        OpenAppDataFolderAsync(Path.GetDirectoryName(DatabasePath)!, "Open database folder");

    [RelayCommand]
    private Task OpenGameIconsFolderAsync() =>
        OpenAppDataFolderAsync(GameIconsPath, "Open game icons folder");

    private async Task OpenAppDataFolderAsync(string path, string context)
    {
        try
        {
            await _folderOpener.OpenAsync(path);
            FileManagementError = string.Empty;
        }
        catch (Exception exception) when (exception is DirectoryNotFoundException or
                                           PlatformNotSupportedException or InvalidOperationException or
                                           IOException or UnauthorizedAccessException)
        {
            FileManagementError = exception.Message;
            await _errorHandler.HandleAsync(exception, context);
        }
    }

    partial void OnGameInstallPathChanged(string value)
    {
        UpdateCurrentHistoryState();
        IsGamePathValid = false;
        if (_isApplyingDetection || _isChangingUiState ||
            CurrentModal is not (RelayModal.AddGame or RelayModal.EditGame))
        {
            return;
        }

        ScheduleGameDetection(value);
    }

    partial void OnGameNameChanged(string value)
    {
        UpdateCurrentHistoryState();
        if (!_isApplyingDetection && !_isChangingUiState)
        {
            _manualGameFieldsChanged = true;
            if (_matchedCatalogGame is not null && !_manualIconSelected)
            {
                GameIconPath = null;
            }
            _matchedCatalogGame = null;
            OnPropertyChanged(nameof(IsCatalogGameMatched));
            _sourceAppId = null;
            CancelCatalogSearch();
            ClearCatalogSuggestions();
            CatalogStatus = string.Empty;
            if (CurrentModal is RelayModal.AddGame or RelayModal.EditGame && value.Trim().Length >= 2)
            {
                var cancellation = new CancellationTokenSource();
                _catalogCancellation = cancellation;
                _ = SearchCatalogAsync(value.Trim(), cancellation);
            }
            UpdateCurrentHistoryState();
        }
    }

    private void CancelCatalogSearch()
    {
        var cancellation = _catalogCancellation;
        _catalogCancellation = null;
        cancellation?.Cancel();
        IsCatalogLoading = false;
    }

    private async Task SearchCatalogAsync(string query, CancellationTokenSource cancellation)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(300), cancellation.Token);
            IsCatalogLoading = true;
            var results = await _gameCatalog.SearchAsync(query, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_catalogCancellation, cancellation))
            {
                return;
            }

            ClearCatalogSuggestions();
            foreach (var result in results.Take(8))
            {
                CatalogSuggestions.Add(new CatalogSuggestionViewModel(result));
            }

            SelectedCatalogSuggestion = CatalogSuggestions.FirstOrDefault();
            CatalogStatus = results.Count == 0 ? "Brak wyników. Możesz dodać grę ręcznie." : "Wyniki katalogu Steam";
            await LoadCatalogSuggestionDetailsAsync(CatalogSuggestions.ToArray(), cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException or System.Text.Json.JsonException)
        {
            if (ReferenceEquals(_catalogCancellation, cancellation))
            {
                CatalogStatus = "Katalog jest niedostępny. Możesz dodać grę ręcznie.";
                await _errorHandler.HandleAsync(exception, "Search game catalog");
            }
        }
        finally
        {
            if (ReferenceEquals(_catalogCancellation, cancellation))
            {
                _catalogCancellation = null;
                IsCatalogLoading = false;
            }
            cancellation.Dispose();
        }
    }

    private async Task LoadCatalogSuggestionDetailsAsync(
        IReadOnlyList<CatalogSuggestionViewModel> suggestions, CancellationToken cancellationToken)
    {
        await Parallel.ForEachAsync(
            suggestions,
            new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = cancellationToken },
            async (suggestion, token) =>
            {
                if (!string.IsNullOrWhiteSpace(suggestion.TinyImageUrl))
                {
                    try
                    {
                        var imageBytes = await GetCatalogPreviewBytesAsync(suggestion.TinyImageUrl, token);
                        using var stream = new MemoryStream(imageBytes, writable: false);
                        var bitmap = new Bitmap(stream);
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            if (CatalogSuggestions.Contains(suggestion))
                            {
                                suggestion.Icon = bitmap;
                            }
                            else
                            {
                                bitmap.Dispose();
                            }
                        });
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or
                                                       IOException or InvalidDataException)
                    {
                        await _logger.WriteAsync("WARN", $"Nie udało się pobrać miniatury katalogu: {exception.Message}", token);
                    }
                }

                try
                {
                    var year = await _gameCatalog.GetReleaseYearAsync(suggestion.Game.Id, token);
                    if (year is not null)
                    {
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            if (CatalogSuggestions.Contains(suggestion))
                            {
                                suggestion.ReleaseYear = year;
                            }
                        });
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or
                                                   IOException or System.Text.Json.JsonException)
                {
                    await _logger.WriteAsync("WARN", $"Nie udało się pobrać daty premiery z katalogu: {exception.Message}", token);
                }
            });
    }

    private async Task<byte[]> GetCatalogPreviewBytesAsync(string imageUrl, CancellationToken cancellationToken)
    {
        lock (_catalogPreviewImageCache)
        {
            if (_catalogPreviewImageCache.TryGetValue(imageUrl, out var cached))
            {
                return cached;
            }
        }

        using var response = await CatalogImageClient.GetAsync(
            imageUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > MaximumCatalogPreviewBytes)
        {
            throw new InvalidDataException("Miniatura katalogu przekracza dozwolony rozmiar.");
        }

        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var destination = new MemoryStream();
        var buffer = new byte[8 * 1024];
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (destination.Length + read > MaximumCatalogPreviewBytes)
            {
                throw new InvalidDataException("Miniatura katalogu przekracza dozwolony rozmiar.");
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        var bytes = destination.ToArray();
        if (!IsCatalogPreviewImage(bytes))
        {
            throw new InvalidDataException("Katalog zwrócił nieprawidłowy plik miniatury.");
        }

        lock (_catalogPreviewImageCache)
        {
            if (_catalogPreviewImageCache.Count >= 64)
            {
                _catalogPreviewImageCache.Remove(_catalogPreviewImageCache.Keys.First());
            }

            _catalogPreviewImageCache[imageUrl] = bytes;
        }

        return bytes;
    }

    private static bool IsCatalogPreviewImage(byte[] bytes) =>
        bytes.Length >= 8 &&
        (bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
         (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF));

    private void ClearCatalogSuggestions()
    {
        SelectedCatalogSuggestion = null;
        foreach (var suggestion in CatalogSuggestions)
        {
            suggestion.Dispose();
        }

        CatalogSuggestions.Clear();
    }

    partial void OnSelectedCatalogSuggestionChanged(CatalogSuggestionViewModel? value)
    {
        foreach (var suggestion in CatalogSuggestions)
        {
            suggestion.IsHighlighted = ReferenceEquals(suggestion, value);
        }
    }

    [RelayCommand]
    private async Task SelectCatalogGameAsync(CatalogGame? game)
    {
        if (game is null)
        {
            return;
        }

        CancelCatalogSearch();
        ClearCatalogSuggestions();
        _matchedCatalogGame = game;
        OnPropertyChanged(nameof(IsCatalogGameMatched));
        _sourceAppId = game.Id;
        _manualGameFieldsChanged = true;
        _isApplyingDetection = true;
        try
        {
            GameName = game.Name;
            GamePlatform = game.Source;
            GameIconPath = null;
            _manualIconSelected = false;
            CatalogStatus = $"Dopasowano: {game.Name} ({game.Source})";
        }
        finally
        {
            _isApplyingDetection = false;
        }
        UpdateCurrentHistoryState();

        if (CurrentModal == RelayModal.AddGame && string.IsNullOrWhiteSpace(GameInstallPath))
        {
            try
            {
                var installation = await _gameDetectionService.FindInstalledSteamGameAsync(game.Id);
                if (_matchedCatalogGame == game && installation is not null)
                {
                    await SetGamePathAsync(installation.InstallPath);
                    if (IsGamePathValid)
                    {
                        GameDetectionStatus = "Lokalizacja znaleziona w bibliotece Steam.";
                    }
                }
                else if (_matchedCatalogGame == game)
                {
                    GameDetectionStatus = "Nie znaleziono lokalnej instalacji. Wskaż folder gry ręcznie.";
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                               InvalidDataException or ArgumentException or NotSupportedException)
            {
                GameDetectionStatus = "Nie udało się odczytać lokalnych manifestów Steam.";
                await _errorHandler.HandleAsync(exception, "Find local Steam installation");
            }
        }

        try
        {
            var icon = await _gameIcons.SaveBestIconAsync(_draftId, new GameDetectionResult
            {
                InstallPath = GameInstallPath,
                SuggestedName = game.Name,
                Platform = game.Source,
                SourceAppId = game.Id
            });
            if (_matchedCatalogGame == game)
            {
                GameIconPath = icon;
                if (icon is null)
                {
                    CatalogStatus = "Dopasowano grę; grafika jest niedostępna.";
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            CatalogStatus = "Dopasowano grę, ale nie udało się zapisać grafiki.";
            await _errorHandler.HandleAsync(exception, "Fetch catalog artwork");
        }
    }

    partial void OnGameExecutablePathChanged(string value)
    {
        UpdateCurrentHistoryState();
        if (!_isApplyingDetection && !_isChangingUiState)
        {
            _manualGameFieldsChanged = true;
        }
    }

    partial void OnGameVersionChanged(string value)
    {
        UpdateCurrentHistoryState();
        if (!_isApplyingDetection && !_isChangingUiState)
        {
            _manualGameFieldsChanged = true;
        }
    }

    partial void OnGamePlatformChanged(string value)
    {
        UpdateCurrentHistoryState();
        if (!_isApplyingDetection && !_isChangingUiState)
        {
            _manualGameFieldsChanged = true;
        }
    }

    partial void OnGameIconPathChanged(string? value)
    {
        _gameIconPreview?.Dispose();
        _gameIconPreview = null;
        _gameIconPreviewLoaded = false;
        OnPropertyChanged(nameof(GameIconPreview));
        OnPropertyChanged(nameof(HasGameIconPreview));
        UpdateCurrentHistoryState();
    }

    partial void OnCurrentModalChanged(RelayModal value)
    {
        if (value is not (RelayModal.AddGame or RelayModal.EditGame))
        {
            CancelPendingDetection();
            CancelCatalogSearch();
            ClearCatalogSuggestions();
        }

        OnPropertyChanged(nameof(IsEditingGame));
        OnPropertyChanged(nameof(IsDeleteModConfirmationOpen));
        OnPropertyChanged(nameof(IsDisableModConfirmationOpen));
        OnPropertyChanged(nameof(GameModalTitle));
        OnPropertyChanged(nameof(GameSaveButtonText));
    }

    partial void OnDependentModsTextChanged(string value) =>
        OnPropertyChanged(nameof(HasDependentMods));

    partial void OnIsRestartModConfirmationChanged(bool value)
    {
        OnPropertyChanged(nameof(IsRestartConfirmationDescriptionVisible));
        OnPropertyChanged(nameof(IsDeleteConfirmationDescriptionVisible));
    }

    partial void OnIsDependencyOperationConfirmationChanged(bool value)
    {
        OnPropertyChanged(nameof(IsRestartConfirmationDescriptionVisible));
        OnPropertyChanged(nameof(IsDeleteConfirmationDescriptionVisible));
    }

    [RelayCommand]
    private async Task ChooseModFilesAsync()
    {
        var files = await _filePicker.PickFilesAsync();
        foreach (var file in files)
        {
            if (IsSupportedModArchive(file))
                QueueModArchive(file);
        }
    }

    [RelayCommand]
    private async Task ChooseModTargetAsync()
    {
        var folder = await _filePicker.PickFolderAsync();
        if (!string.IsNullOrWhiteSpace(folder))
            ModTargetPath = folder;
    }

    [RelayCommand]
    private async Task ChooseModFolderAsync()
    {
        var folder = await _filePicker.PickFolderAsync();
        if (!string.IsNullOrWhiteSpace(folder))
        {
            AddModPreviewItems([folder]);
        }
    }

    [RelayCommand]
    private async Task SavePreferencesAsync()
    {
        await _settingsStore.SaveAsync(new AppSettings
        {
            Theme = "Orange / Black",
            Language = Language,
            DynamicPushEnabled = DynamicPushEnabled,
            DynamicHaloEnabled = DynamicHaloEnabled,
            SoftShadowEnabled = SoftShadowEnabled,
            AnimationsEnabled = AnimationsEnabled
        });
        OnPropertyChanged(nameof(IsDynamicPushDisabled));
        OnPropertyChanged(nameof(IsAnimationsDisabled));
        OnPropertyChanged(nameof(IsSoftShadowDisabled));
        OnPropertyChanged(nameof(EngineWidgetSize));
        OnPropertyChanged(nameof(EngineHaloOpacity));
        OnPropertyChanged(nameof(EngineHaloFillOpacity));
    }

    [RelayCommand]
    private void GoBack()
    {
        if (!CanGoBack)
        {
            return;
        }

        _historyIndex--;
        RestoreState(_history[_historyIndex]);
        NotifyHistoryAvailabilityChanged();
    }

    [RelayCommand]
    private void GoForward()
    {
        if (!CanGoForward)
        {
            return;
        }

        _historyIndex++;
        RestoreState(_history[_historyIndex]);
        NotifyHistoryAvailabilityChanged();
    }

    [RelayCommand]
    public async Task RunEngineDemoAsync()
    {
        if (_engineCancellation is not null || EngineState == RelayEngineState.Working)
        {
            return;
        }

        _engineCancellation = new CancellationTokenSource();
        var token = _engineCancellation.Token;
        EngineProgress = 0;
        CheckRevealProgress = 0;
        IsFinishFlashVisible = false;
        EngineState = RelayEngineState.Working;

        try
        {
            for (var value = 1; value <= 100; value++)
            {
                token.ThrowIfCancellationRequested();
                EngineProgress = value;
                await Task.Delay(_demoTickInterval, token);
            }

            EngineState = RelayEngineState.Completed;
            IsFinishFlashVisible = true;
            CheckRevealProgress = 0;
            var flashDuration = TimeSpan.FromMilliseconds(Math.Min(1_000, _completionDisplayDuration.TotalMilliseconds));
            await Task.Delay(flashDuration, token);
            IsFinishFlashVisible = false;
            CheckRevealProgress = 1;
            await Task.Delay(_completionDisplayDuration - flashDuration, token);
            await Task.Delay(_idleReturnDelay, token);
            CheckRevealProgress = 0;
            EngineProgress = 0;
            EngineState = RelayEngineState.Idle;
        }
        finally
        {
            _engineCancellation.Dispose();
            _engineCancellation = null;
        }
    }

    public void SetNaviExpanded(bool expanded) => IsNaviExpanded = expanded;

    private void OnRelayShieldProgressChanged(
        object? sender,
        RelayShieldProgress progress)
    {
        var update = () =>
        {
            EngineState = RelayEngineState.Working;
            EngineProgress = progress.Percent;
            _engineTitleOverride = progress.Phase;
            _engineDescriptionOverride = progress.Description;
            IsFinishFlashVisible = false;
            OnPropertyChanged(nameof(EngineTitle));
            OnPropertyChanged(nameof(EngineDescription));
            OnPropertyChanged(nameof(EngineProgressLabel));
        };
        if (!_isAvaloniaUiAvailable || Dispatcher.UIThread.CheckAccess())
            update();
        else
            _ = Dispatcher.UIThread.InvokeAsync(update);
    }

    private void OnSafeScanProgressChanged(
        object? sender,
        SafeScanProgress progress)
    {
        var update = () =>
        {
            EngineState = RelayEngineState.Working;
            EngineProgress = progress.Percent;
            if (SelectedGame?.Id == _safeScanGameId)
                VirusScanStatus = progress.Processed > 0
                    ? $"Skan: {progress.Processed}/{progress.Total}"
                    : "Przygotowanie Safe Scan";
            _engineTitleOverride = "SAFE SCAN";
            _engineDescriptionOverride = progress.Description;
            OnPropertyChanged(nameof(EngineTitle));
            OnPropertyChanged(nameof(EngineDescription));
        };
        if (!_isAvaloniaUiAvailable || Dispatcher.UIThread.CheckAccess())
            update();
        else
            _ = Dispatcher.UIThread.InvokeAsync(update);
    }

    partial void OnIsNaviExpandedChanged(bool value) => OnPropertyChanged(nameof(NaviPanelHeight));

    private static bool IsSupportedModArchive(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".zip", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".rar", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".7z", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".pck", StringComparison.OrdinalIgnoreCase);
    }

    public void QueueModArchive(string archivePath)
    {
        if (!IsSupportedModArchive(archivePath))
        {
            DropPreviewMessage = "Obsługiwane są archiwa ZIP, RAR, 7Z oraz pliki PCK.";
            return;
        }

        if (!_pendingModArchivePaths.Contains(archivePath, StringComparer.OrdinalIgnoreCase))
            _pendingModArchivePaths.Add(archivePath);

        var name = Path.GetFileName(archivePath);
        if (!ModPreviewItems.Contains(name, StringComparer.OrdinalIgnoreCase))
            ModPreviewItems.Add(name);
        OnPropertyChanged(nameof(HasModPreviewItems));
        DropPreviewMessage =
            $"Wybrane archiwa: {_pendingModArchivePaths.Count}. Zatwierdź, aby rozpocząć import i instalację.";
        UpdateCurrentHistoryState();
    }

    [RelayCommand]
    private async Task ConfirmModImportAsync()
    {
        if (_pendingModArchivePaths.Count == 0)
        {
            DropPreviewMessage = "Wybierz archiwum ZIP, RAR, 7Z lub PCK. Sam wybór nie rozpoczyna instalacji.";
            return;
        }

        ChangeUiState(CloseModalCore);
        var archivePaths = _pendingModArchivePaths.ToArray();
        var game = SelectedGame?.Model;
        var existingModIds = game is null || _modRepository is null
            ? new HashSet<Guid>()
            : (await _modRepository.GetByGameAsync(game.Id))
                .Select(mod => mod.Id)
                .ToHashSet();

        foreach (var archivePath in archivePaths)
        {
            var imported = await ImportModArchiveAsync(archivePath, autoActivate: false);
            if (!imported)
                break;
        }

        _pendingModArchivePaths.Clear();
        if (game is not null && _modRepository is not null)
        {
            var importedMods = await _modRepository.GetByGameAsync(game.Id);
            foreach (var mod in importedMods.Where(mod =>
                         !existingModIds.Contains(mod.Id)
                         && mod.Status.Equals("NIEZAINSTALOWANY", StringComparison.OrdinalIgnoreCase)))
            {
                var modCard = _allModCards.FirstOrDefault(card => card.Id == mod.Id)
                    ?? new ModCardViewModel(mod);
                await InstallModForGameAsync(modCard, game);
            }

            if (_modShieldResults is not null && SelectedGame?.Id == game.Id)
                _ = RefreshModScanAsync(game.Id);
        }
    }

    public Task<bool> ImportModArchiveAsync(string archivePath) =>
        ImportModArchiveAsync(archivePath, autoActivate: true);

    private async Task<bool> ImportModArchiveAsync(string archivePath, bool autoActivate)
    {
        if (!IsSupportedModArchive(archivePath) || SelectedGame is null)
        {
            DropPreviewMessage = "Obsługiwane są archiwa ZIP, RAR, 7Z oraz pliki PCK.";
            return false;
        }

        if (_modLibraryService is null || _modRepository is null)
        {
            DropPreviewMessage = "Biblioteka modów jest niedostępna.";
            return false;
        }

        var game = SelectedGame;
        if (!TryBeginGameOperation(game.Id, out var operation))
        {
            DropPreviewMessage = GameOperationBlockedMessage;
            return false;
        }
        IDisposable? operationLease = operation;
        try
        {
            DropPreviewMessage = "INSTALOWANIE";
            _engineTitleOverride = "SHIELD";
            _engineDescriptionOverride = "Microsoft Defender skanuje oryginalne archiwum.";
            EngineState = RelayEngineState.Working;
            EngineProgress = 10;
            var result = await _modLibraryService.ImportAsync(
                game.Id,
                game.Name,
                game.InstallPath,
                archivePath);
            if (result.IsAlreadyInLibrary && result.ExistingMod is { } existingMod)
            {
                if (SelectedGame?.Id == game.Id
                    && !_allModCards.Any(card => card.Id == existingMod.Id))
                {
                    _allModCards.Add(new ModCardViewModel(existingMod));
                    ApplyModSearch();
                }

                ModPreviewItems.Clear();
                ModPreviewItems.Add(existingMod.Name);
                OnPropertyChanged(nameof(HasModPreviewItems));
                DropPreviewMessage = $"{existingMod.Name} jest już w bibliotece; nie utworzono duplikatu.";
                await CompleteEngineOperationAsync();
                return true;
            }

            var mod = new Mod
            {
                Id = result.ModId,
                GameId = game.Id,
                Name = result.Name,
                ArchivePath = result.ArchivePath,
                ArchiveSize = result.ArchiveSize,
                Format = result.Format,
                ModType = result.ModType,
                ErrorMessage = result.CompatibilityMessage,
                Status = "NIEZAINSTALOWANY",
                Identity = result.Identity
            };
            await _modRepository.UpsertAsync(mod);
            var importedUpdateResult = await TryApplyImportedArchiveAsUpdateAsync(
                    game,
                    mod,
                    () =>
                    {
                        operationLease?.Dispose();
                        operationLease = null;
                    },
                    CancellationToken.None);
            if (importedUpdateResult == ImportedArchiveUpdateResult.Applied)
            {
                return true;
            }
            if (importedUpdateResult == ImportedArchiveUpdateResult.Failed)
                autoActivate = false;

            var modCard = new ModCardViewModel(mod);
            if (SelectedGame?.Id == game.Id)
            {
                _allModCards.Add(modCard);
                ApplyModSearch();
            }
            if (_modShieldResults is not null && result.ArchiveScan is not null)
                await _modShieldResults.RecordAsync(mod, result.ArchiveScan, result.ExtractedScan);
            ModPreviewItems.Clear();
            ModPreviewItems.Add(mod.Name);
            OnPropertyChanged(nameof(HasModPreviewItems));
            DropPreviewMessage = $"{mod.Name} · {mod.Format} · {mod.ArchiveSize / 1024d / 1024d:0.0} MB"
                + (string.IsNullOrWhiteSpace(result.CompatibilityMessage)
                    ? string.Empty
                    : Environment.NewLine + result.CompatibilityMessage);
            await CompleteEngineOperationAsync();
            ScheduleConnectDetection(game.Id, mod.Id);
            if (autoActivate)
                await InstallModForGameAsync(
                    modCard,
                    game.Model,
                    operationAlreadyHeld: operationLease is not null);
            if (autoActivate && _modShieldResults is not null && SelectedGame?.Id == game.Id)
                _ = RefreshModScanAsync(mod.GameId);
            return true;
        }

        catch (Exception exception)
        {
            if (exception is RelayShieldThreatException threat)
            {
                DropPreviewMessage = "SHIELD zablokował dodanie moda. Sprawdź powiadomienie.";
                await ShowShieldThreatAsync(
                    threat.Message,
                    threat.Scan,
                    threat.ModName,
                    gameName: game.Model.Name);
            }
            else if (exception.Message.Contains("SHIELD wykrył", StringComparison.OrdinalIgnoreCase))
            {
                DropPreviewMessage = "SHIELD zablokował dodanie moda. Sprawdź powiadomienie.";
                await ShowShieldThreatAsync(
                    "SHIELD wykrył zagrożenie i wstrzymał dodanie moda.",
                    gameName: game.Model.Name);
            }
            else
            {
                DropPreviewMessage = "Nie udało się dodać moda. Sprawdź DIAGNOSTICS przed ponowieniem.";
                ResetEngineAfterFailure();
                await _errorHandler.HandleAsync(exception, "Mod installation");
                if (_diagnostics is null)
                {
                    AddModOperationNotification(
                        "Nie udało się dodać moda",
                        game.Model,
                        new Mod { GameId = game.Id, Name = Path.GetFileNameWithoutExtension(archivePath) },
                        "Relay nie potwierdził zakończenia operacji. Sprawdź DIAGNOSTICS przed ponowieniem.",
                        []);
                }
                else
                {
                    await ApplyDiagnosticsNotificationsAsync();
                }
            }
            return false;
        }
        finally
        {
            operationLease?.Dispose();
        }
    }

    private enum ImportedArchiveUpdateResult
    {
        NotApplicable,
        Applied,
        Failed
    }

    private async Task<ImportedArchiveUpdateResult> TryApplyImportedArchiveAsUpdateAsync(
        GameCardViewModel game,
        Mod importedMod,
        Action releaseOperation,
        CancellationToken cancellationToken)
    {
        if (_connectService is null
            || _modUpdateDetection is null
            || _modUpdateApplyService is null
            || _modWarehouse is null
            || _modRepository is null
            || importedMod.Identity is not
            {
                Confidence: ModIdentityConfidence.Confirmed,
                OriginalId: { Length: > 0 },
                Version: { Length: > 0 }
            } importedIdentity)
        {
            return ImportedArchiveUpdateResult.NotApplicable;
        }

        var existingMods = (await _modRepository.GetByGameAsync(game.Id, cancellationToken))
            .Where(candidate => candidate.Id != importedMod.Id)
            .Where(candidate => HasSameConfirmedModIdentity(candidate.Identity, importedIdentity))
            .ToArray();
        if (existingMods.Length == 0)
            return ImportedArchiveUpdateResult.NotApplicable;

        var lookupResults = await _connectService.FindMatchesAsync(new ConnectDetectionInput
        {
            GameId = game.Id,
            GameName = game.Name,
            ModId = importedMod.Id,
            ModName = importedMod.Name,
            ArchivePath = importedMod.ArchivePath,
            ArchiveFileName = string.IsNullOrWhiteSpace(importedMod.ArchivePath)
                ? null
                : Path.GetFileName(importedMod.ArchivePath),
            Identity = importedIdentity
        }, cancellationToken);
        var candidates = lookupResults
            .Where(result => result.Status == ConnectPlatformOperationStatus.Succeeded && !result.IsStale)
            .SelectMany(result => result.Sources)
            .Where(candidate => candidate.Status == ConnectSourceStatus.Confirmed
                && candidate.GameId == game.Id
                && candidate.ModId == importedMod.Id
                && !string.IsNullOrWhiteSpace(candidate.DownloadedFileId)
                && string.Equals(
                    candidate.InstalledVersion,
                    importedIdentity.Version,
                    StringComparison.OrdinalIgnoreCase)
                && candidate.Files.Any(file =>
                    string.Equals(file.Id, candidate.DownloadedFileId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(file.Version, importedIdentity.Version, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        var matches = new List<(Mod Existing, ModConnectSource Source, string FileId)>();
        foreach (var existing in existingMods)
        {
            var source = await _connectService.GetSourceAsync(game.Id, existing.Id, cancellationToken);
            if (source is null
                || source.Status is not (ConnectSourceStatus.Confirmed or ConnectSourceStatus.Manual)
                || string.IsNullOrWhiteSpace(source.PlatformGameId)
                || string.IsNullOrWhiteSpace(source.PlatformModId))
            {
                continue;
            }

            foreach (var candidate in candidates.Where(candidate =>
                         candidate.Platform == source.Platform
                         && string.Equals(candidate.PlatformGameId, source.PlatformGameId, StringComparison.OrdinalIgnoreCase)
                         && string.Equals(candidate.PlatformModId, source.PlatformModId, StringComparison.OrdinalIgnoreCase)
                         && (string.IsNullOrWhiteSpace(source.PackageId)
                             || string.Equals(candidate.PackageId, source.PackageId, StringComparison.OrdinalIgnoreCase))))
            {
                matches.Add((existing, source, candidate.DownloadedFileId!));
            }
        }

        if (matches.Count != 1)
            return ImportedArchiveUpdateResult.NotApplicable;

        var match = matches[0];
        await _modUpdateDetection.CheckModAsync(
            game.Id,
            match.Existing.Id,
            force: true,
            cancellationToken);
        var updates = (await _modUpdateDetection.GetActiveNotificationsAsync(cancellationToken))
            .Where(notification =>
                notification.GameId == game.Id
                && notification.ModId == match.Existing.Id
                && notification.Platform == match.Source.Platform
                && notification.Status == ModUpdateStatus.UpdateAvailable
                && notification.GameCompatibility != ModUpdateCompatibility.Incompatible
                && notification.LoaderCompatibility != ModUpdateCompatibility.Incompatible
                && string.Equals(
                    notification.AvailableVersion,
                    importedIdentity.Version,
                    StringComparison.OrdinalIgnoreCase)
                && string.Equals(notification.AvailableFileId, match.FileId, StringComparison.OrdinalIgnoreCase));
        var matchingUpdates = updates.ToArray();
        if (matchingUpdates.Length != 1)
            return ImportedArchiveUpdateResult.NotApplicable;
        var update = matchingUpdates[0];

        var archiveIssues = await _modWarehouse.VerifyArchivesAsync(game.Model, [importedMod], cancellationToken);
        if (archiveIssues.Count > 0)
            throw new InvalidDataException(
                "Nie można potwierdzić archiwum nowej wersji w STORAGE: "
                + string.Join(" ", archiveIssues.Select(issue => issue.Description)));

        var stagedDeletion = _modWarehouse.StageDeleteMod(game.Model, importedMod)
            ?? throw new IOException("Nie udało się zabezpieczyć wpisu tymczasowej wersji moda.");
        var stagedArchivePath = Path.Combine(stagedDeletion.StagedPath, Path.GetFileName(importedMod.ArchivePath!));
        if (!File.Exists(stagedArchivePath))
        {
            _modWarehouse.RestoreStagedModDeletion(stagedDeletion);
            throw new FileNotFoundException("Nie znaleziono archiwum w tymczasowej kopii STORAGE.", stagedArchivePath);
        }

        if (!await _modRepository.DeleteAsync(importedMod.Id, cancellationToken))
        {
            _modWarehouse.RestoreStagedModDeletion(stagedDeletion);
            throw new InvalidOperationException("Nie udało się usunąć tymczasowego wpisu przed zastąpieniem moda.");
        }

        releaseOperation();
        ModUpdateApplyResult result;
        try
        {
            result = await _modUpdateApplyService.ApplyAsync(
                update,
                stagedArchivePath,
                cancellationToken: cancellationToken);
        }
        catch
        {
            _modWarehouse.RestoreStagedModDeletion(stagedDeletion);
            await _modRepository.UpsertAsync(importedMod, CancellationToken.None);
            throw;
        }

        if (!result.Succeeded)
        {
            _modWarehouse.RestoreStagedModDeletion(stagedDeletion);
            await _modRepository.UpsertAsync(importedMod, CancellationToken.None);
            UpdateApplyMessage = result.Message;
            await _logger.WriteAsync(
                "WARN",
                $"Manual mod replacement failed for game {game.Id}, mod {match.Existing.Id}: {result.Message}",
                cancellationToken);
            AddModOperationNotification(
                "Nieudana aktualizacja moda",
                game.Model,
                match.Existing,
                result.Message,
                []);
            await CompleteEngineOperationAsync();
            return ImportedArchiveUpdateResult.Failed;
        }

        string? archiveCleanupWarning = null;
        try
        {
            archiveCleanupWarning = _modWarehouse.CommitStagedModDeletion(stagedDeletion).CleanupWarning;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            _modWarehouse.RestoreStagedModDeletion(stagedDeletion);
            await _modRepository.UpsertAsync(importedMod, CancellationToken.None);
            var rollback = await _modUpdateApplyService.RestorePreviousVersionAsync(
                game.Id,
                match.Existing.Id,
                CancellationToken.None);
            throw new IOException(
                rollback.RollbackCompleted == true
                    ? "Nie udało się usunąć tymczasowego archiwum; przywrócono poprzednią wersję moda."
                    : "Nie udało się usunąć tymczasowego archiwum ani potwierdzić rollbacku: "
                        + rollback.Description,
                exception);
        }

        var completedMessage = archiveCleanupWarning is null
            ? result.Message
            : result.Message + " " + archiveCleanupWarning;
        UpdateApplyMessage = completedMessage;
        UpdateApplyProgress = 100;
        HasUpdateApplyProgress = true;
        var updatedMod = (await _modRepository.GetByGameAsync(game.Id, cancellationToken))
            .FirstOrDefault(candidate => candidate.Id == match.Existing.Id);
        if (updatedMod is not null)
        {
            UpdateModCard(updatedMod);
            if (_allModCards.FirstOrDefault(card => card.Id == updatedMod.Id) is { } updatedCard)
                await RefreshPreviousVersionRestoreAvailabilityAsync([updatedCard]);
        }

        await _modUpdateDetection.InvalidateAsync(game.Id, match.Existing.Id, cancellationToken);
        await ApplyModUpdateNotificationsAsync(cancellationToken);
        await RefreshModScanAsync(game.Id);
        await RefreshDependencyResultsAfterOperationAsync(game.Model);
        AddModOperationNotification(
            "Mod zaktualizowany",
            game.Model,
            updatedMod ?? match.Existing,
            completedMessage,
            []);
        await CompleteEngineOperationAsync();
        return ImportedArchiveUpdateResult.Applied;
    }

    private static bool HasSameConfirmedModIdentity(ModIdentity? existing, ModIdentity incoming) =>
        incoming.Confidence == ModIdentityConfidence.Confirmed
        && !string.IsNullOrWhiteSpace(incoming.OriginalId)
        && existing is
        {
            Confidence: ModIdentityConfidence.Confirmed,
            OriginalId: { Length: > 0 }
        }
        && existing.GameId == incoming.GameId
        && !string.Equals(existing.Engine, "Unknown", StringComparison.OrdinalIgnoreCase)
        && string.Equals(existing.Engine, incoming.Engine, StringComparison.OrdinalIgnoreCase)
        && string.Equals(existing.OriginalId, incoming.OriginalId, StringComparison.OrdinalIgnoreCase);

    private async Task DetectConnectSourceAsync(
        Guid gameId,
        Guid modId,
        CancellationToken cancellationToken)
    {
        var retry = false;
        try
        {
            if (_connectService is null)
                return;

            var input = (await _connectService.GetDetectionInputsAsync(gameId, cancellationToken))
                .FirstOrDefault(candidate => candidate.ModId == modId);
            if (input is not null)
                retry = await RunConnectDetectionAsync(input, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            retry = true;
            await _logger.WriteAsync(
                "WARNING",
                $"CONNECT source detection failed for mod {modId}: {exception.GetType().Name}",
                CancellationToken.None);
        }
        finally
        {
            UpdateConnectDetectionRetry(gameId, modId, retry);
        }
    }

    private void ScheduleConnectDetection(Guid gameId, Guid modId)
    {
        if (_connectService is null || !_connectDetectionScheduledMods.TryAdd(modId, 0))
            return;

        if (_backgroundTaskRunner is not null)
            _ = _backgroundTaskRunner.RunAsync(
                cancellationToken => DetectConnectSourceAsync(gameId, modId, cancellationToken));
        else
            _ = DetectConnectSourceAsync(gameId, modId, CancellationToken.None);
    }

    private void ScheduleExistingConnectDetection(Guid gameId)
    {
        if (_connectService is null || !_connectDetectionScheduledGames.TryAdd(gameId, 0))
            return;

        if (_backgroundTaskRunner is not null)
            _ = _backgroundTaskRunner.RunAsync(
                cancellationToken => DetectExistingConnectSourcesAsync(gameId, cancellationToken));
        else
            _ = DetectExistingConnectSourcesAsync(gameId, CancellationToken.None);
    }

    private void ScheduleExistingModUpdateChecks(Guid gameId)
    {
        if (_modUpdateDetection is null
            || _modRepository is null
            || _gameRepository is null
            || !_modUpdateChecksScheduledGames.TryAdd(gameId, 0))
        {
            return;
        }

        if (_backgroundTaskRunner is not null)
            _ = _backgroundTaskRunner.RunAsync(
                cancellationToken => CheckExistingModUpdatesAsync(gameId, cancellationToken));
        else
            _ = CheckExistingModUpdatesAsync(gameId, CancellationToken.None);
    }

    private void ScheduleModUpdateCheck(Guid gameId, Guid modId)
    {
        if (_modUpdateDetection is null || !_modUpdateChecksScheduledMods.TryAdd(modId, 0))
            return;

        if (_backgroundTaskRunner is not null)
            _ = _backgroundTaskRunner.RunAsync(
                cancellationToken => CheckModUpdateAsync(gameId, modId, cancellationToken));
        else
            _ = CheckModUpdateAsync(gameId, modId, CancellationToken.None);
    }

    private async Task CheckModUpdateAsync(
        Guid gameId,
        Guid modId,
        CancellationToken cancellationToken)
    {
        try
        {
            await _modUpdateDetection!.CheckModAsync(
                gameId, modId, cancellationToken: cancellationToken);
            if (!await RefreshGameMismatchNotificationsAsync(gameId, modId, cancellationToken))
                await ApplyModUpdateNotificationsAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await _logger.WriteAsync(
                "ERROR",
                $"CONNECT update check failed after mod activation {modId}: {exception}",
                CancellationToken.None);
            Game? game = null;
            try
            {
                game = _gameRepository is null
                    ? null
                    : (await _gameRepository.GetAllAsync(CancellationToken.None))
                        .FirstOrDefault(candidate => candidate.Id == gameId);
            }
            catch (Exception lookupException)
            {
                await _logger.WriteAsync(
                    "WARNING",
                    $"Could not load game {gameId} while reporting its update-check failure: {lookupException}",
                    CancellationToken.None);
            }
            await RunOnUiThreadAsync(() => AddModOperationNotification(
                "Nie udało się sprawdzić aktualizacji",
                game ?? new Game { Id = gameId, Name = "Nieznana gra", InstallPath = string.Empty },
                new Mod { GameId = gameId, Name = "CONNECT" },
                exception.Message,
                []));
        }
    }

    private async Task CheckExistingModUpdatesAsync(
        Guid gameId,
        CancellationToken cancellationToken)
    {
        Game? game = null;
        try
        {
            game = (await _gameRepository!.GetAllAsync(cancellationToken))
                .FirstOrDefault(candidate => candidate.Id == gameId);
            if (game is null)
                throw new KeyNotFoundException($"Nie znaleziono gry {gameId} dla weryfikacji aktualizacji.");

            var mods = await _modRepository!.GetByGameAsync(gameId, cancellationToken);
            await _modUpdateDetection!.CheckDueAsync(game, mods, cancellationToken);
            if (!await RefreshGameMismatchNotificationsAsync(gameId, null, cancellationToken))
                await ApplyModUpdateNotificationsAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await _logger.WriteAsync(
                "ERROR",
                $"User-initiated CONNECT update check failed for game {gameId}: {exception}",
                CancellationToken.None);
            await RunOnUiThreadAsync(() => AddModOperationNotification(
                "Nie udało się sprawdzić aktualizacji",
                game ?? new Game { Id = gameId, Name = "Nieznana gra", InstallPath = string.Empty },
                new Mod { GameId = gameId, Name = "CONNECT" },
                exception.Message,
                []));
        }
    }

    private async Task DetectExistingConnectSourcesAsync(
        Guid gameId,
        CancellationToken cancellationToken)
    {
        try
        {
            if (_connectService is null)
                return;

            var inputs = await _connectService.GetDetectionInputsAsync(gameId, cancellationToken);
            foreach (var input in inputs)
            {
                if (input.ExistingSource?.Status is ConnectSourceStatus.Manual or ConnectSourceStatus.Confirmed
                    || IsConnectDetectionRetryDelayed(input.ModId)
                    || !_connectDetectionScheduledMods.TryAdd(input.ModId, 0))
                {
                    continue;
                }

                var retry = await RunConnectDetectionAsync(input, cancellationToken);
                UpdateConnectDetectionRetry(gameId, input.ModId, retry);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await _logger.WriteAsync(
                "WARNING",
                $"CONNECT existing-source detection failed for game {gameId}: {exception.GetType().Name}",
                CancellationToken.None);
        }
    }

    private async Task<bool> RunConnectDetectionAsync(
        ConnectDetectionInput input,
        CancellationToken cancellationToken)
    {
        try
        {
            if (_connectService is null)
                return false;

            var results = await _connectService.FindMatchesAsync(input, cancellationToken);
            var hasMismatch = await RefreshGameMismatchNotificationsAsync(input.GameId, input.ModId, cancellationToken);
            var retry = results.Any(result => ShouldRetryConnectDetection(result.Status));
            foreach (var result in results.Where(result =>
                         result.IsStale
                         || result.IsPartial
                         || result.Status is not ConnectPlatformOperationStatus.Succeeded
                             and not ConnectPlatformOperationStatus.NotFound
                             and not ConnectPlatformOperationStatus.InsufficientEvidence))
            {
                await _logger.WriteAsync(
                    result.IsStale || result.IsPartial ? "WARNING" : "INFO",
                    $"CONNECT source detection for mod {input.ModId}: {result.Platform} {result.Status}"
                    + (result.IsStale ? " (stale)" : string.Empty)
                    + (result.IsPartial ? " (partial)" : string.Empty),
                    cancellationToken);
            }

            var confirmedSource = await _connectService.GetSourceAsync(
                input.GameId,
                input.ModId,
                cancellationToken);
            if (confirmedSource?.Status == ConnectSourceStatus.Confirmed
                && !hasMismatch
                && !SameConnectSource(input.ExistingSource, confirmedSource)
                && _modUpdateDetection is not null)
            {
                var mod = _modRepository is null
                    ? null
                    : (await _modRepository.GetByGameAsync(input.GameId, cancellationToken))
                        .FirstOrDefault(candidate => candidate.Id == input.ModId);
                if (mod?.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase) == true
                    || mod?.Status.Equals("WYŁĄCZONY", StringComparison.OrdinalIgnoreCase) == true)
                {
                    await _modUpdateDetection.InvalidateAsync(
                        input.GameId,
                        input.ModId,
                        cancellationToken);
                    await _modUpdateDetection.CheckModAsync(
                        input.GameId,
                        input.ModId,
                        force: true,
                        cancellationToken);
                    await ApplyModUpdateNotificationsAsync(cancellationToken);
                }
            }
            return retry;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            await _logger.WriteAsync(
                "WARNING",
                $"CONNECT source detection failed for mod {input.ModId}: {exception.GetType().Name}",
                CancellationToken.None);
            return true;
        }
    }

    private async Task<bool> RefreshGameMismatchNotificationsAsync(
        Guid gameId, Guid? modId, CancellationToken cancellationToken)
    {
        if (_connectService is not IGameMismatchEvidence evidence
            || _modRepository is null || _gameRepository is null)
            return false;
        var game = (await _gameRepository.GetAllAsync(cancellationToken))
            .FirstOrDefault(candidate => candidate.Id == gameId);
        if (game is null)
            return false;
        var mods = await _modRepository.GetByGameAsync(gameId, cancellationToken);
        var found = false;
        foreach (var mod in mods.Where(candidate => modId is null || candidate.Id == modId))
        {
            if (await evidence.GetCachedMismatchAsync(game, mod, cancellationToken) is not { } mismatch)
                continue;
            found = true;
            await RunOnUiThreadAsync(() => AddModOperationNotification(
                "Niezgodność gry", game, mod, mismatch, []));
        }
        if (found)
        {
            await ApplyDependencyNotificationsAsync(cancellationToken);
            await ApplyModUpdateNotificationsAsync(cancellationToken);
        }
        return found;
    }

    private void SchedulePendingConnectDetectionRetries(
        Guid gameId,
        CancellationToken cancellationToken)
    {
        if (_connectService is null || cancellationToken.IsCancellationRequested)
            return;

        var now = DateTimeOffset.UtcNow;
        foreach (var (modId, retry) in _connectDetectionRetryQueue)
        {
            if (retry.GameId != gameId
                || retry.RetryAfter > now
                || !_connectDetectionScheduledMods.TryAdd(modId, 0))
                continue;
            if (!_connectDetectionRetryQueue.TryRemove(modId, out _))
            {
                _connectDetectionScheduledMods.TryRemove(modId, out _);
                continue;
            }

            if (_backgroundTaskRunner is not null)
                _ = _backgroundTaskRunner.RunAsync(
                    token => DetectConnectSourceAsync(retry.GameId, modId, token));
            else
                _ = DetectConnectSourceAsync(retry.GameId, modId, cancellationToken);
        }
    }

    private void UpdateConnectDetectionRetry(Guid gameId, Guid modId, bool retry)
    {
        if (retry)
        {
            _connectDetectionRetryQueue[modId] =
                (gameId, DateTimeOffset.UtcNow.AddMinutes(60));
            _connectDetectionScheduledMods.TryRemove(modId, out _);
        }
        else
        {
            _connectDetectionRetryQueue.TryRemove(modId, out _);
        }
    }

    private bool IsConnectDetectionRetryDelayed(Guid modId) =>
        _connectDetectionRetryQueue.TryGetValue(modId, out var retry)
        && retry.RetryAfter > DateTimeOffset.UtcNow;

    private static bool ShouldRetryConnectDetection(ConnectPlatformOperationStatus status) =>
        status is ConnectPlatformOperationStatus.Offline
            or ConnectPlatformOperationStatus.ConnectionFailed
            or ConnectPlatformOperationStatus.TimedOut
            or ConnectPlatformOperationStatus.RateLimited
            or ConnectPlatformOperationStatus.AuthenticationRequired
            or ConnectPlatformOperationStatus.AccessDenied
            or ConnectPlatformOperationStatus.NotConfigured;

    private static bool SameConnectSource(
        ModConnectSource? left,
        ModConnectSource right) =>
        left is not null
        && left.Platform == right.Platform
        && left.Status == right.Status
        && string.Equals(left.PlatformGameId, right.PlatformGameId, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.PlatformModId, right.PlatformModId, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.PackageId, right.PackageId, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.DownloadedFileId, right.DownloadedFileId, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.InstalledVersion, right.InstalledVersion, StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    private async Task SafeScanAsync()
    {
        if (IsSafeScanRunning
            || SelectedGame is null
            || _safeScan is null
            || _modRepository is null)
        {
            return;
        }

        var game = SelectedGame;
        if (!TryBeginGameOperation(game.Id, out var operation))
        {
            VirusScanStatus = GameOperationBlockedMessage;
            _engineTitleOverride = "OPERACJA ZABLOKOWANA";
            _engineDescriptionOverride = VirusScanStatus;
            OnPropertyChanged(nameof(EngineTitle));
            OnPropertyChanged(nameof(EngineDescription));
            return;
        }
        using var operationLease = operation;
        bool isGameRunning;
        try
        {
            isGameRunning = await IsGameRunningAsync(game.Model, CancellationToken.None);
        }
        catch (Exception exception)
        {
            await _logger.WriteAsync("ERROR", $"Safe Scan game-state check failed: {exception}");
            ResetEngineAfterFailure();
            _engineTitleOverride = "SAFE SCAN";
            _engineDescriptionOverride = exception.Message;
            OnPropertyChanged(nameof(EngineTitle));
            OnPropertyChanged(nameof(EngineDescription));
            return;
        }

        if (isGameRunning)
        {
            ResetEngineAfterFailure();
            _engineTitleOverride = "OPERACJA ZABLOKOWANA";
            _engineDescriptionOverride =
                "Zamknij uruchomioną grę przed rozpoczęciem Safe Scan.";
            OnPropertyChanged(nameof(EngineTitle));
            OnPropertyChanged(nameof(EngineDescription));
            VirusScanStatus = "Gra działa · skanowanie zablokowane";
            return;
        }

        IsSafeScanRunning = true;
        _safeScanGameId = game.Id;
        Interlocked.Increment(ref _modScanRefreshVersion);
        HasVirusScanData = false;
        VirusScanProgress = 0;
        VirusScanStatus = "Przygotowanie Safe Scan";
        SetEngineStage("SAFE SCAN", "Zapisuję stan aktywnych modów i wycofuję wdrożenia.");
        EngineState = RelayEngineState.Working;

        try
        {
            var mods = await _modRepository.GetByGameAsync(
                game.Id,
                CancellationToken.None);
            var result = await _safeScan.ScanAsync(
                game.Model,
                mods,
                CancellationToken.None);

            foreach (var updated in result.UpdatedMods)
            {
                var card = _allModCards.FirstOrDefault(item => item.Id == updated.Id);
                card?.Update(updated);
            }
            await RefreshDependencyResultsAfterOperationAsync(game.Model);

            if (result.Threats > 0 || result.Errors > 0)
            {
                ResetEngineAfterFailure();
                _engineTitleOverride = "SAFE SCAN";
                _engineDescriptionOverride =
                    $"{result.Threats} zagrożonych, {result.Errors} niezweryfikowanych; zagrożone mody pozostają niewdrożone.";
                OnPropertyChanged(nameof(EngineTitle));
                OnPropertyChanged(nameof(EngineDescription));
                await _logger.WriteAsync(
                    "WARN",
                    $"Safe Scan zakończył się: clean={result.Clean}, threats={result.Threats}, errors={result.Errors}",
                    CancellationToken.None);
            }
            else
            {
                await CompleteEngineOperationAsync(completedTitle: "SAFE SCAN");
            }
        }
        catch (OperationCanceledException)
        {
            if (SelectedGame?.Id == game.Id)
                VirusScanStatus = "Operacja przerwana · trwa zabezpieczenie odzysku";
            ResetEngineAfterFailure();
        }
        catch (Exception exception)
        {
            if (SelectedGame?.Id == game.Id)
                VirusScanStatus = "Błąd Safe Scan · wdrożenia zabezpieczone";
            ResetEngineAfterFailure();
            _engineTitleOverride = "SAFE SCAN";
            _engineDescriptionOverride = exception.Message;
            OnPropertyChanged(nameof(EngineTitle));
            OnPropertyChanged(nameof(EngineDescription));
            await _logger.WriteAsync("ERROR", $"Safe Scan failure: {exception}", CancellationToken.None);
        }
        finally
        {
            IsSafeScanRunning = false;
            _safeScanGameId = null;
            if (SelectedGame?.Id == game.Id && _modShieldResults is not null)
                await RefreshModScanAsync(game.Id);
        }
    }

    [RelayCommand]
    private async Task CheckActiveLoadOrderAsync()
    {
        if (!CanCheckLoadOrder || SelectedGame is null || _modLoadOrderService is null)
            return;

        var game = SelectedGame.Model;
        if (!TryBeginGameOperation(game.Id, out var operation))
        {
            ShowLoadOrderError(GameOperationBlockedMessage);
            return;
        }

        using var operationLease = operation;
        IsLoadOrderCheckRunning = true;
        try
        {
            if (_safeScan is not null && await _safeScan.HasPendingRecoveryAsync(game.Id))
                throw new InvalidOperationException(
                    "Najpierw wyjaśnij odzyskiwanie po Safe Scan; kolejność nie może zostać wiarygodnie sprawdzona.");

            IReadOnlyList<Mod> mods = _modRepository is null
                ? []
                : await _modRepository.GetByGameAsync(game.Id, CancellationToken.None);
            var stale = _modLibraryService is { } modLibrary
                ? await Task.Run(() => mods.Where(mod => !modLibrary.IsIdentityCurrent(mod)).Select(mod => mod.Id).ToHashSet())
                : null;
            var record = await _modLoadOrderService.RefreshAsync(game, CancellationToken.None, stale);

            Exception? notificationFailure = null;
            if (_dependencyNotifications is not null && _modRepository is not null)
            {
                try
                {
                    await _dependencyNotifications.SynchronizeLoadOrderAsync(
                        game,
                        mods,
                        CancellationToken.None);
                    await ApplyDependencyNotificationsAsync(CancellationToken.None);
                }
                catch (Exception exception)
                {
                    notificationFailure = exception;
                    await _logger.WriteAsync(
                        "ERROR",
                        $"Load-order notification refresh failed for game {game.Id}: {exception}");
                }
            }

            Exception? compatibilityFailure = null;
            try
            {
                await RefreshModCompatibilityFromStoredChecksAsync(game, CancellationToken.None);
            }
            catch (Exception exception)
            {
                compatibilityFailure = exception;
                await _logger.WriteAsync(
                    "ERROR",
                    $"Load-order compatibility refresh failed for game {game.Id}: {exception}");
            }

            ShowLoadOrderResult(record, mods, notificationFailure, compatibilityFailure);
        }
        catch (Exception exception)
        {
            await _logger.WriteAsync(
                "ERROR",
                $"Manual load-order check failed for game {game.Id}: {exception}");
            ShowLoadOrderError(exception.Message);
        }
        finally
        {
            IsLoadOrderCheckRunning = false;
        }
    }

    private void ShowLoadOrderResult(
        ModLoadOrderRecord record,
        IReadOnlyList<Mod> mods,
        Exception? notificationFailure,
        Exception? compatibilityFailure)
    {
        var hasMismatch = record.Status is ModLoadOrderStatus.Invalid
            or ModLoadOrderStatus.Cyclic
            or ModLoadOrderStatus.Conflicting;
        LoadOrderResultTitle = record.Status switch
        {
            _ when hasMismatch => "Wykryto niezgodność",
            ModLoadOrderStatus.NotRequired => "Sortowanie niewymagane",
            ModLoadOrderStatus.Undetermined => "Nie można potwierdzić kolejności",
            ModLoadOrderStatus.Unsupported => "Nieobsługiwany loader",
            _ => "Przewidywana kolejność ładowania"
        };
        LoadOrderResultLabel = hasMismatch
            ? "Mody objęte wykrytymi wymaganiami:"
            : record.Status switch
            {
                ModLoadOrderStatus.NotRequired => string.Empty,
                ModLoadOrderStatus.Ordered => "Przewidywana kolejność aktywnych modów:",
                _ => "Aktywne mody objęte wynikiem:"
            };
        LoadOrderResultMessage = record.Status switch
        {
            _ when hasMismatch => string.Join(Environment.NewLine, record.Issues
                .Where(issue => issue.Kind != ModLoadOrderIssueKind.CannotDetermine)
                .Select(issue => issue.Reason).Distinct()),
            ModLoadOrderStatus.Undetermined =>
                string.Join(Environment.NewLine, record.Issues.Select(issue => issue.Reason).Distinct()),
            ModLoadOrderStatus.NotRequired => record.PredictedModIds.Count == 0
                ? "Brak aktywnych modów."
                : "Jeden aktywny mod nie wymaga ustalania kolejności.",
            ModLoadOrderStatus.Unsupported =>
                "Relay nie obsługuje reguł kolejności używanego loadera.",
            _ =>
                "Nie wykryto sprzecznych deklaracji. Relay pokazuje prognozę na podstawie dostępnych danych; rzeczywisty porządek loadera nie jest odczytywany."
        };
        if (notificationFailure is not null)
        {
            LoadOrderResultMessage += Environment.NewLine
                + $"Nie udało się odświeżyć powiadomień: {notificationFailure.Message}";
        }
        if (compatibilityFailure is not null)
        {
            LoadOrderResultMessage += Environment.NewLine
                + $"Nie udało się odświeżyć zgodności modów: {compatibilityFailure.Message}";
        }

        LoadOrderModalMods.Clear();
        var mismatchIssues = record.Issues.Where(issue => issue.Kind != ModLoadOrderIssueKind.CannotDetermine);
        var modIds = hasMismatch
            ? mismatchIssues.SelectMany(issue => issue.ModIds)
            : record.Status == ModLoadOrderStatus.NotRequired
                ? []
                : record.PredictedModIds.Concat(record.UnorderedModIds);
        var modsById = mods.ToDictionary(mod => mod.Id);
        var names = modIds
            .Distinct()
            .Select(id => modsById.TryGetValue(id, out var mod) ? mod.Name : null)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Cast<string>()
            .ToArray();
        if (names.Length == 0 && hasMismatch)
            names = mismatchIssues.SelectMany(issue => issue.ModNames)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

        for (var index = 0; index < names.Length; index++)
            LoadOrderModalMods.Add(new(index + 1, names[index]));

        LoadOrderResultNotice = record.Status == ModLoadOrderStatus.NotRequired
            ? string.Empty : LoadOrderApplyUnavailableMessage;
        CurrentModal = RelayModal.LoadOrderResult;
    }

    private void ShowLoadOrderError(string message)
    {
        LoadOrderModalMods.Clear();
        LoadOrderResultTitle = "Nie udało się sprawdzić kolejności";
        LoadOrderResultLabel = "Szczegóły:";
        LoadOrderResultMessage = message;
        LoadOrderResultNotice = LoadOrderApplyUnavailableMessage;
        CurrentModal = RelayModal.LoadOrderResult;
    }

    [RelayCommand]
    private async Task ReverifyActiveModsAsync()
    {
        if (SelectedGame is null
            || _modLibraryService is null
            || _modRepository is null)
            return;
        if (_modDependencyCheckService is null)
        {
            const string error = "Usługa weryfikacji zależności nie jest dostępna.";
            await _logger.WriteAsync("ERROR", error, CancellationToken.None);
            ResetEngineAfterFailure();
            EngineState = RelayEngineState.Error;
            _engineTitleOverride = "BŁĄD CHECK";
            _engineDescriptionOverride = error;
            OnPropertyChanged(nameof(EngineTitle));
            OnPropertyChanged(nameof(EngineDescription));
            return;
        }

        var game = SelectedGame.Model;
        if (!TryBeginGameOperation(game.Id, out var operation))
        {
            var error = IsStartupRecoveryComplete
                ? "Inna operacja dla tej gry jest już w toku; CHECK nie został uruchomiony."
                : GameOperationBlockedMessage + " CHECK nie został uruchomiony.";
            _engineTitleOverride = "CHECK WSTRZYMANY";
            _engineDescriptionOverride = error;
            OnPropertyChanged(nameof(EngineTitle));
            OnPropertyChanged(nameof(EngineDescription));
            return;
        }
        using var operationLease = operation;
        try
        {
            await ReverifyActiveModsCoreAsync(game);
        }
        catch (Exception exception)
        {
            FailCompatibilityVerification(game.Id, "Nie udało się zweryfikować kompatybilności");
            await _logger.WriteAsync("ERROR", $"CHECK failed for game {game.Id}: {exception}");
            ResetEngineAfterFailure();
            _engineTitleOverride = "BŁĄD CHECK";
            _engineDescriptionOverride = exception.Message;
            EngineState = RelayEngineState.Error;
            OnPropertyChanged(nameof(EngineTitle));
            OnPropertyChanged(nameof(EngineDescription));
        }
    }

    private async Task ReverifyActiveModsCoreAsync(Game game)
    {
        if (_safeScan is not null && await _safeScan.HasPendingRecoveryAsync(game.Id))
            throw new InvalidOperationException("Poprzedni Safe Scan wymaga wyjaśnienia stanu odzyskiwania przed CHECK.");
        var modRepository = _modRepository ?? throw new InvalidOperationException("Repozytorium modów nie jest dostępne.");
        var modLibrary = _modLibraryService ?? throw new InvalidOperationException("Biblioteka modów nie jest dostępna.");
        var dependencyCheck = _modDependencyCheckService ?? throw new InvalidOperationException("Usługa weryfikacji zależności nie jest dostępna.");
        var mods = await modRepository.GetByGameAsync(game.Id);
        SetEngineStage("CHECK", "Odświeżam tożsamości i deklaracje zależności.");
        var staleIdentityModIds = await RefreshModIdentitiesAsync(
            game,
            mods,
            CancellationToken.None);
        mods = await modRepository.GetByGameAsync(game.Id);
        var activeMods = mods
            .Where(mod => mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
            .ToList();

        SetEngineStage("PONOWNE WDRAŻANIE", "Weryfikuję aktywne mody wybranej gry.");
        var deploymentProblems = new List<string>();
        var repaired = 0;
        for (var index = 0; index < activeMods.Count; index++)
        {
            var mod = activeMods[index];
            EngineProgress = activeMods.Count == 0
                ? 100
                : (int)Math.Round((index + 1) * 100d / activeMods.Count);
            var result = await modLibrary.VerifyAsync(
                mod,
                game.InstallPath);
            if (!result.IsHealthy)
            {
                deploymentProblems.Add(string.IsNullOrWhiteSpace(result.ErrorMessage)
                    ? $"{mod.Name}: nie udało się zweryfikować wdrożenia"
                    : $"{mod.Name}: {result.ErrorMessage}");
                continue;
            }
            repaired += result.RepairedPaths.Count;
        }

        mods = await modRepository.GetByGameAsync(game.Id);
        var deploymentState = await modLibrary.VerifyDeploymentStateAsync(
            game,
            mods,
            CancellationToken.None);
        BeginCompatibilityVerification(game.Id);
        var compatibilityProgress = new CallbackProgress<ModDependencyCheckProgress>(
            progress =>
            {
                if (SelectedGame?.Id == game.Id)
                    CompatibilityVerificationProgress = progress.Percent;
            });
        var dependencyResults = await dependencyCheck.CheckAsync(
            game,
            mods,
            deploymentState,
            staleIdentityModIds,
            CancellationToken.None,
            compatibilityProgress);
        await PublishDependencyCheckNotificationsAsync(
            game, mods, dependencyResults, CancellationToken.None);
        await RefreshModCompatibilityAsync(
            game,
            mods,
            dependencyResults,
            staleIdentityModIds,
            CancellationToken.None);
        var modsById = mods.ToDictionary(mod => mod.Id);
        var dependencyProblems = dependencyResults
            .Where(record => modsById.TryGetValue(record.SourceModId, out var mod)
                && mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
            .SelectMany(record => record.Results
                .Where(result => result.IsProblem)
                .Select(result =>
                    $"{modsById[record.SourceModId].Name}: "
                    + $"{result.Status} {result.TargetIdentifier ?? (result.Kind == ModDependencyKind.Analysis ? "Analiza" : result.Kind.ToString())} — {result.Reason}"))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (deploymentProblems.Count > 0 || dependencyProblems.Count > 0)
        {
            var message = string.Join(Environment.NewLine, deploymentProblems.Concat(dependencyProblems));
            ResetEngineAfterFailure();
            EngineState = RelayEngineState.Error;
            _engineTitleOverride = deploymentProblems.Count > 0
                ? "BŁĄD WDRAŻANIA"
                : "PROBLEM ZALEŻNOŚCI";
            _engineDescriptionOverride = message;
            OnPropertyChanged(nameof(EngineTitle));
            OnPropertyChanged(nameof(EngineDescription));
            OnPropertyChanged(nameof(EngineStateLabel));
            return;
        }

        await CompleteEngineOperationAsync(completedTitle: "WSZYSTKO GRA");
    }

    private async Task<bool> CanActivateModAsync(Game game, Mod mod)
    {
        if (_modDependencyCheckService is null
            || _modLibraryService is null
            || _modRepository is null)
        {
            AddModOperationNotification(
                "Zablokowano aktywację moda",
                game,
                mod,
                "Nie można wykonać weryfikacji SHIELD i wymaganych zależności przed zmianą plików.",
                [], announceAgain: true);
            return false;
        }

        try
        {
            var mods = await _modRepository.GetByGameAsync(game.Id);
            if (_modShieldResults is not null)
            {
                var shield = await _modShieldResults.GetSummaryAsync(game.Id, [mod], CancellationToken.None);
                if (shield.Clean != 1 || shield.Unverified != 0)
                {
                    AddModOperationNotification(
                        "Zablokowano aktywację moda",
                        game,
                        mod,
                        "SHIELD nie potwierdził aktualnego, czystego wyniku dla tego moda.",
                        [], announceAgain: true);
                    _engineTitleOverride = "AKTYWACJA ZABLOKOWANA";
                    _engineDescriptionOverride = "Wymagana jest aktualna weryfikacja SHIELD.";
                    EngineState = RelayEngineState.Error;
                    OnPropertyChanged(nameof(EngineTitle));
                    OnPropertyChanged(nameof(EngineDescription));
                    OnPropertyChanged(nameof(EngineStateLabel));
                    return false;
                }
            }
            var staleIdentityModIds = await RefreshModIdentitiesAsync(game, mods, CancellationToken.None);
            mods = await _modRepository.GetByGameAsync(game.Id);
            if (!mods.Any(candidate => candidate.Id == mod.Id))
                throw new InvalidOperationException("Moda nie ma już w bibliotece wybranej gry.");

            if (_connectService is not null
                && await _connectService.GetConfirmedGameMismatchAsync(
                    game, mods.Single(candidate => candidate.Id == mod.Id)) is { } mismatch)
            {
                AddModOperationNotification("Niezgodność gry", game, mod, mismatch, [], announceAgain: true);
                _allModCards.FirstOrDefault(card => card.Id == mod.Id)?.SetActivationBlock(mismatch);
                await ApplyDependencyNotificationsAsync();
                await ApplyModUpdateNotificationsAsync();
                return false;
            }

            var deployment = await _modLibraryService.VerifyDeploymentStateAsync(
                game,
                mods,
                CancellationToken.None);
            var records = await _modDependencyCheckService.EvaluateAsync(
                game,
                mods,
                deployment,
                staleIdentityModIds,
                CancellationToken.None);
            var record = records.FirstOrDefault(item => item.SourceModId == mod.Id);
            var blockers = record?.Results
                .Where(result => result.IsProblem
                    && result.AnalysisStatus.IsConclusive()
                    && result.Confidence == ModIdentityConfidence.Confirmed
                    && (result.Kind is ModDependencyKind.Required
                        or ModDependencyKind.LoaderVersion
                        or ModDependencyKind.GameVersion)
                    && (result.Status is ModDependencyCheckStatus.Missing
                        or ModDependencyCheckStatus.Disabled
                        or ModDependencyCheckStatus.VersionMismatch))
                .ToArray() ?? [];
            if (blockers.Length > 0)
            {
                var category = blockers.Any(result => result.Kind == ModDependencyKind.GameVersion)
                    ? "Niezgodność wersji gry"
                    : blockers.All(result => result.TargetKind == ModDependencyTargetKind.Loader)
                        ? "Brak wymaganego loadera" : "Brak wymaganej zależności";
                _allModCards.FirstOrDefault(card => card.Id == mod.Id)?.SetActivationBlock(
                    $"{category}: {blockers.First().TargetIdentifier}");
                var reasons = string.Join(
                    Environment.NewLine,
                    blockers.Select(result =>
                        $"- {result.TargetIdentifier ?? result.Kind.ToString()}: {result.Reason}"));
                if (_dependencyNotifications is not null)
                    await PublishDependencyCheckNotificationsAsync(
                        game, mods, records, CancellationToken.None, activationModId: mod.Id);
                else
                    AddModOperationNotification(
                    "Zablokowano aktywację moda",
                    game,
                    mod,
                    $"Potwierdzone wymagania nie są spełnione:{Environment.NewLine}{reasons}",
                    blockers
                        .Where(result => result.TargetModId.HasValue)
                        .Select(result => mods.FirstOrDefault(candidate => candidate.Id == result.TargetModId)?.Name)
                        .OfType<string>(),
                    announceAgain: true);
                _engineTitleOverride = "AKTYWACJA ZABLOKOWANA";
                _engineDescriptionOverride = blockers.First().Reason;
                EngineState = RelayEngineState.Error;
                OnPropertyChanged(nameof(EngineTitle));
                OnPropertyChanged(nameof(EngineDescription));
                OnPropertyChanged(nameof(EngineStateLabel));
                return false;
            }

            var uncertain = record?.Results
                .Where(result =>
                    result.Status == ModDependencyCheckStatus.Ambiguous && result.IsProblem
                    || result.Kind == ModDependencyKind.Analysis
                        && !result.AnalysisStatus.IsConclusive()
                        && result.AnalysisStatus is not (ModDependencyAnalysisStatus.NotAnalyzed
                            or ModDependencyAnalysisStatus.Analyzing
                            or ModDependencyAnalysisStatus.Unknown))
                .ToArray() ?? [];
            if (uncertain.Length > 0 || record is null)
            {
                var reasons = uncertain.Length == 0
                    ? "Nie otrzymano wyniku CHECK dla wybranego moda."
                    : string.Join(
                        Environment.NewLine,
                        uncertain.Select(result =>
                            $"- {result.TargetIdentifier ?? result.Kind.ToString()}: {result.Reason}"));
                AddModOperationNotification(
                    "Niepewne wymagania moda",
                    game,
                    mod,
                    $"Nie blokują aktywacji, ale nie udało się ich jednoznacznie potwierdzić:{Environment.NewLine}{reasons}",
                    []);
            }

            if (_modConflictCheckService is not null)
            {
                var conflictCheck = await _modConflictCheckService.CheckAsync(
                    game,
                    mods,
                    CancellationToken.None);
                var activeOtherModIds = mods
                    .Where(candidate => candidate.Id != mod.Id
                        && candidate.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
                    .Select(candidate => candidate.Id)
                    .ToHashSet();
                var blockingConflicts = conflictCheck.Findings
                    .Where(finding =>
                        finding.ModIds.Contains(mod.Id)
                        && finding.ModIds.Any(activeOtherModIds.Contains)
                        && finding.Confidence == ModConflictConfidence.High
                        && (finding.State is ModConflictState.FileConflict
                                or ModConflictState.DeclaredConflict
                            || finding.State == ModConflictState.PotentialConflict
                                && finding.Source.Equals("FileIndex", StringComparison.OrdinalIgnoreCase)
                                && finding.ProblemPaths.Count > 0))
                    .ToArray();
                if (blockingConflicts.Length > 0)
                {
                    var conflictingIds = blockingConflicts
                        .SelectMany(finding => finding.ModIds)
                        .Where(id => id != mod.Id)
                        .ToHashSet();
                    var conflictingNames = mods
                        .Where(candidate => conflictingIds.Contains(candidate.Id))
                        .Select(candidate => candidate.Name)
                        .ToArray();
                    var reasons = string.Join(
                        Environment.NewLine,
                        blockingConflicts.Select(finding =>
                            finding.Reason
                            + (finding.ProblemPaths.Count == 0
                                ? string.Empty
                                : $" ({string.Join(", ", finding.ProblemPaths)})"))
                            .Distinct(StringComparer.Ordinal));
                    var message =
                        $"Aktywacja utworzyłaby potwierdzony konflikt:{Environment.NewLine}{reasons}";
                    _allModCards.FirstOrDefault(card => card.Id == mod.Id)?.SetActivationBlock(message);
                    AddModOperationNotification(
                        "Zablokowano aktywację moda",
                        game,
                        mod,
                        message,
                        conflictingNames,
                        announceAgain: true);
                    _engineTitleOverride = "AKTYWACJA ZABLOKOWANA";
                    _engineDescriptionOverride = "Rozstrzygnij potwierdzony konflikt przed aktywacją.";
                    EngineState = RelayEngineState.Error;
                    OnPropertyChanged(nameof(EngineTitle));
                    OnPropertyChanged(nameof(EngineDescription));
                    OnPropertyChanged(nameof(EngineStateLabel));
                    return false;
                }
            }

            _allModCards.FirstOrDefault(card => card.Id == mod.Id)?.SetActivationBlock(null);
            return true;
        }
        catch (Exception exception)
        {
            await _logger.WriteAsync(
                "ERROR",
                $"Activation dependency preflight failed for mod {mod.Id} in game {game.Id}: {exception}");
            AddModOperationNotification(
                "Zablokowano aktywację moda",
                game,
                mod,
                $"Nie można zweryfikować zależności przed zmianą plików. Operacja została wstrzymana: {exception.Message}",
                [], announceAgain: true);
            return false;
        }
    }

    private static bool IsManagedLoaderMod(Mod mod) =>
        mod.ModType.StartsWith("Relay Managed Loader:", StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    private async Task InstallModAsync(ModCardViewModel modCard)
    {
        if (SelectedGame is null)
            return;

        await InstallModForGameAsync(modCard, SelectedGame.Model);
    }

    private async Task InstallModForGameAsync(
        ModCardViewModel modCard,
        Game game,
        bool operationAlreadyHeld = false)
    {
        if (_modLibraryService is null || _modRepository is null)
            return;

        IDisposable? operation = null;
        if (!operationAlreadyHeld && !TryBeginGameOperation(game.Id, out operation))
        {
            AddModOperationNotification(
                "Operacja wstrzymana",
                game,
                modCard.Model,
                GameOperationBlockedMessage,
                []);
            return;
        }
        using var operationLease = operation;
        if (!await CanActivateModAsync(game, modCard.Model))
            return;

        if (_modLoaderService is not null)
        {
            try
            {
                var preparation = await _modLoaderService.PrepareInstallAsync(game, modCard.Model);
                if (preparation.IsLoaderMod && preparation.ErrorMessage is not null)
                {
                    ShowLoaderConfirmationError(
                        "Nie można bezpiecznie dobrać loadera",
                        preparation.ErrorMessage);
                    return;
                }
                if (preparation.IsLoaderMod && preparation.Plan is { } plan)
                {
                    _pendingLoaderGame = game;
                    _pendingLoaderModCard = modCard;
                    _pendingLoaderPlan = plan;
                    _pendingLoaderExistingFiles = [];
                    IsLoaderReplacementConfirmation = false;
                    IsLoaderConfirmationError = false;
                    await PrepareLoaderPackageAsync(game, modCard, plan);
                    return;
                }
            }
            catch (Exception exception)
            {
                await _logger.WriteAsync("ERROR", $"Mod loader preparation failed: {exception}");
                ShowLoaderConfirmationError("Nie udało się przygotować loadera", exception.Message);
                return;
            }
        }

        await InstallModContentAsync(modCard, game, dependenciesChecked: true);
    }

    private async Task PrepareLoaderPackageAsync(
        Game game,
        ModCardViewModel modCard,
        ModLoaderInstallPlan plan)
    {
        var cancellation = new CancellationTokenSource();
        _loaderInstallCancellation = cancellation;
        IsLoaderPreparing = true;
        IsLoaderInstallationInProgress = true;
        _engineTitleOverride = "SHIELD";
        _engineDescriptionOverride = $"Pobieranie i weryfikacja {plan.Loader} {plan.Version}.";
        EngineState = RelayEngineState.Working;
        EngineProgress = 0;
        OnPropertyChanged(nameof(EngineTitle));
        OnPropertyChanged(nameof(EngineDescription));

        try
        {
            var result = await _modLoaderService!.InstallAsync(
                game,
                modCard.Model,
                plan,
                [],
                cancellation.Token,
                installationConfirmed: false);
            if (result.IsInstalled || !result.RequiresUserConfirmation)
            {
                throw new InvalidOperationException(
                    "Przygotowanie loadera nie zakończyło się oczekiwanym potwierdzeniem instalacji.");
            }

            _pendingLoaderExistingFiles = result.ExistingFiles;
            IsLoaderReplacementConfirmation = result.RequiresFileReplacementConfirmation;
            LoaderConfirmationTitle = result.RequiresFileReplacementConfirmation
                ? "Potwierdź zastąpienie plików loadera"
                : $"Potwierdź instalację {plan.Loader} {plan.Version}";
            LoaderConfirmationMessage =
                $"{plan.Loader} dla gry {game.Name} został pobrany z oficjalnego repozytorium i przeskanowany przez SHIELD. "
                + $"Wykryto Unity {plan.UnityVersion}, {plan.Runtime}, {plan.Architecture}."
                + (result.RequiresFileReplacementConfirmation
                    ? Environment.NewLine + "Przed instalacją Relay wykona kopie zapasowe wymienionych plików."
                    : Environment.NewLine + "Nie wykryto istniejących plików do zastąpienia.")
                + Environment.NewLine + (result.ErrorMessage ?? "Potwierdź instalację loadera.");
            LoaderExistingFilesText = string.Join(Environment.NewLine, result.ExistingFiles);
            IsLoaderConfirmationError = false;
            IsLoaderConfirmationOpen = true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            CloseLoaderConfirmation();
            DropPreviewMessage = "Przygotowanie loadera anulowano. Nie zmieniono plików gry.";
        }
        catch (Exception exception)
        {
            await _logger.WriteAsync("ERROR", $"Managed loader preparation failed: {exception}");
            ShowLoaderConfirmationError("Nie udało się przygotować loadera", exception.Message);
        }
        finally
        {
            if (ReferenceEquals(_loaderInstallCancellation, cancellation))
                _loaderInstallCancellation = null;
            IsLoaderPreparing = false;
            IsLoaderInstallationInProgress = false;
            cancellation.Dispose();
            if (EngineState == RelayEngineState.Working)
            {
                EngineState = RelayEngineState.Idle;
                EngineProgress = 0;
            }
            _engineTitleOverride = null;
            _engineDescriptionOverride = null;
            OnPropertyChanged(nameof(EngineTitle));
            OnPropertyChanged(nameof(EngineDescription));
        }
    }

    [RelayCommand]
    private async Task ConfirmLoaderInstallAsync()
    {
        if (_pendingLoaderGame is null || _pendingLoaderModCard is null || _pendingLoaderPlan is null
            || _modLoaderService is null || _modLibraryService is null || _modRepository is null
            || IsLoaderConfirmationError)
        {
            return;
        }

        if (IsLoaderInstallationInProgress)
            return;

        var game = _pendingLoaderGame;
        var modCard = _pendingLoaderModCard;
        var plan = _pendingLoaderPlan;
        if (!TryBeginGameOperation(game.Id, out var operation))
        {
            ShowLoaderConfirmationError(
                "Operacja wstrzymana",
                GameOperationBlockedMessage);
            return;
        }
        using var operationLease = operation;
        if (!await CanActivateModAsync(game, modCard.Model))
        {
            CloseLoaderConfirmation();
            return;
        }

        var cancellation = new CancellationTokenSource();
        _loaderInstallCancellation = cancellation;
        IsLoaderInstallationInProgress = true;
        try
        {
            EngineState = RelayEngineState.Working;
            EngineProgress = 0;
            var result = await _modLoaderService.InstallAsync(
                game,
                modCard.Model,
                plan,
                _pendingLoaderExistingFiles,
                cancellation.Token,
                installationConfirmed: true);
            if (result.RequiresUserConfirmation || result.RequiresFileReplacementConfirmation)
            {
                _pendingLoaderExistingFiles = result.ExistingFiles;
                IsLoaderReplacementConfirmation = result.RequiresFileReplacementConfirmation;
                IsLoaderConfirmationError = false;
                LoaderConfirmationTitle = result.RequiresFileReplacementConfirmation
                    ? "Potwierdź zastąpienie plików loadera"
                    : $"Potwierdź instalację {plan.Loader} {plan.Version}";
                LoaderConfirmationMessage = result.ErrorMessage
                    ?? (result.RequiresFileReplacementConfirmation
                        ? "Poniższe pliki gry zostaną zabezpieczone kopią zapasową przed zastąpieniem."
                        : "Potwierdź instalację przeskanowanego loadera.");
                LoaderExistingFilesText = string.Join(Environment.NewLine, result.ExistingFiles);
                EngineState = RelayEngineState.Idle;
                EngineProgress = 0;
                return;
            }

            if (!result.IsInstalled)
            {
                EngineState = RelayEngineState.Idle;
                EngineProgress = 0;
                ShowLoaderConfirmationError(
                    "Nie udało się zainstalować loadera",
                    result.ErrorMessage ?? "Instalacja loadera nie została ukończona.");
                return;
            }

            CloseLoaderConfirmation();
            await InstallModContentAsync(modCard, game, dependenciesChecked: true);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            EngineState = RelayEngineState.Idle;
            EngineProgress = 0;
            ShowLoaderConfirmationError(
                "Operacja anulowana",
                "Pobieranie lub instalacja loadera zostały anulowane. Relay nie kontynuował wdrażania moda.");
        }
        catch (Exception exception)
        {
            await _logger.WriteAsync("ERROR", $"Managed loader installation failed: {exception}");
            EngineState = RelayEngineState.Idle;
            EngineProgress = 0;
            ShowLoaderConfirmationError("Nie udało się zainstalować loadera", exception.Message);
        }
        finally
        {
            if (ReferenceEquals(_loaderInstallCancellation, cancellation))
                _loaderInstallCancellation = null;
            IsLoaderInstallationInProgress = false;
            cancellation.Dispose();
        }
    }

    [RelayCommand]
    private void CancelLoaderInstall()
    {
        if (IsLoaderInstallationInProgress)
        {
            _loaderInstallCancellation?.Cancel();
            if (IsLoaderPreparing)
            {
                _engineDescriptionOverride = "Anulowanie pobierania i weryfikacji loadera...";
                OnPropertyChanged(nameof(EngineDescription));
            }
            else
            {
                LoaderConfirmationMessage = "Relay anuluje operację loadera...";
            }
            return;
        }
        CloseLoaderConfirmation();
    }

    private void ShowLoaderConfirmationError(string title, string message)
    {
        _pendingLoaderGame = null;
        _pendingLoaderModCard = null;
        _pendingLoaderPlan = null;
        _pendingLoaderExistingFiles = [];
        IsLoaderReplacementConfirmation = false;
        IsLoaderConfirmationError = true;
        LoaderConfirmationTitle = title;
        LoaderConfirmationMessage = message;
        LoaderExistingFilesText = string.Empty;
        IsLoaderConfirmationOpen = true;
    }

    private void CloseLoaderConfirmation()
    {
        IsLoaderConfirmationOpen = false;
        IsLoaderConfirmationError = false;
        IsLoaderReplacementConfirmation = false;
        LoaderConfirmationTitle = string.Empty;
        LoaderConfirmationMessage = string.Empty;
        LoaderExistingFilesText = string.Empty;
        _pendingLoaderGame = null;
        _pendingLoaderModCard = null;
        _pendingLoaderPlan = null;
        _pendingLoaderExistingFiles = [];
    }

    private async Task InstallModContentAsync(
        ModCardViewModel modCard,
        Game game,
        bool dependenciesChecked = false)
    {
        if (_modLibraryService is null || _modRepository is null)
            return;
        if (!dependenciesChecked && !await CanActivateModAsync(game, modCard.Model))
            return;

        var shouldCheckUpdates = false;
        using (var operation = _gameOperations?.BeginOperation(game.Id))
        {
            modCard.ModelStatus = "INSTALOWANIE";
            try
            {
                EngineState = RelayEngineState.Working;
                EngineProgress = 35;
                var result = await _modLibraryService.InstallAsync(
                    modCard.Model,
                    game.InstallPath,
                    ModTargetPath);
                var updated = modCard.Model with
                {
                    Status = result.Status,
                    CopiedFilesJson = JsonSerializer.Serialize(result.CopiedFiles),
                    BackupFilesJson = JsonSerializer.Serialize(result.BackupFiles),
                    DeploymentFilesJson = JsonSerializer.Serialize(result.DeploymentFiles),
                    DeploymentMethod = result.DeploymentMethod,
                    ErrorMessage = result.ErrorMessage
                };
                await _modRepository.UpsertAsync(updated);
                modCard.Update(updated);
                if (result.Status == "BŁĄD")
                {
                    await ShowInstallationFailureAsync(
                        updated.Name,
                        result.ErrorMessage ?? "Instalacja moda nie została ukończona.",
                        result.RollbackCompleted,
                        CancellationToken.None,
                        gameName: game.Name);
                    await RefreshDependencyResultsAfterOperationAsync(game);
                }
                else
                {
                    await CompleteEngineOperationAsync();
                    if (result.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
                    {
                        await RefreshDependencyResultsAfterOperationAsync(game);
                        shouldCheckUpdates = true;
                    }
                }
            }
            catch (Exception exception)
            {
                ResetEngineAfterFailure();
                var updated = modCard.Model with
                {
                    Status = "BŁĄD",
                    ErrorMessage = exception.Message
                };
                await _modRepository.UpsertAsync(updated);
                modCard.Update(updated);
                var rollbackCompleted = exception is ModInstallationException installationException
                    ? installationException.RollbackCompleted
                    : (bool?)null;
                await ShowInstallationFailureAsync(
                    updated.Name,
                    exception.Message,
                    rollbackCompleted,
                    CancellationToken.None,
                    gameName: game.Name);
                await RefreshDependencyResultsAfterOperationAsync(game);
            }
        }
        if (shouldCheckUpdates)
            ScheduleModUpdateCheck(game.Id, modCard.Id);
    }

    [RelayCommand]
    private async Task DisableModAsync(ModCardViewModel modCard)
    {
        if (_modLibraryService is null || _modRepository is null)
            return;

        try
        {
            var game = await ResolveGameForModAsync(modCard.Model.GameId);
            if (!TryBeginGameOperation(game.Id, out var operation))
            {
                AddModOperationNotification(
                    "Operacja wstrzymana",
                    game,
                    modCard.Model,
                    GameOperationBlockedMessage,
                    []);
                return;
            }
            using var operationLease = operation;
            var dependents = await GetActiveDependentsAsync(game, modCard.Model, CancellationToken.None);
            if (dependents.Count > 0)
            {
                OpenDependentOperationConfirmation(
                    modCard,
                    DependentModOperation.Disable,
                    dependents);
                AddModOperationNotification(
                    "Wykryto próbę wyłączenia wymaganej zależności",
                    game,
                    modCard.Model,
                    "Aktywne mody wymagają tego moda. Oczekiwanie na potwierdzenie wspólnego wyłączenia.",
                    dependents.Select(item => item.Mod.Name));
                return;
            }

            await ExecuteDependentModOperationAsync(
                game,
                modCard,
                DependentModOperation.Disable,
                []);
        }
        catch (Exception exception)
        {
            await _logger.WriteAsync("ERROR", $"Disable mod operation failed for {modCard.Id}: {exception}");
            AddModOperationNotification(
                "Nie udało się wyłączyć moda",
                SelectedGame?.Model,
                modCard.Model,
                exception.Message,
                []);
        }
    }

    public void SetEngineHovered(bool hovered)
    {
        IsEngineHovered = hovered;
        OnPropertyChanged(nameof(IsEngineHaloVisible));
        OnPropertyChanged(nameof(EngineHaloOpacity));
        OnPropertyChanged(nameof(EngineWidgetSize));
        OnPropertyChanged(nameof(EngineHaloFillOpacity));
        OnPropertyChanged(nameof(EngineHoloOpacity));
    }

    public void AddModPreviewItems(IEnumerable<string> paths)
    {
        foreach (var path in paths.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            var normalized = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var name = Path.GetFileName(normalized);
            if (string.IsNullOrWhiteSpace(name))
            {
                name = normalized;
            }

            if (!ModPreviewItems.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                ModPreviewItems.Add(name);
            }
        }

        OnPropertyChanged(nameof(HasModPreviewItems));
        if (ModPreviewItems.Count > 0)
        {
            DropPreviewMessage = $"{ModPreviewItems.Count} element(y) w podglądzie — nic nie zostało zaimportowane";
        }

        UpdateCurrentHistoryState();
    }

    private void ChangeUiState(Action update)
    {
        var before = CaptureState();
        _isChangingUiState = true;
        UiSnapshot after;
        try
        {
            update();
            after = CaptureState();
        }
        finally
        {
            _isChangingUiState = false;
        }

        if (before == after)
        {
            return;
        }

        if (_historyIndex < _history.Count - 1)
        {
            _history.RemoveRange(_historyIndex + 1, _history.Count - _historyIndex - 1);
        }

        _history.Add(after);
        _historyIndex = _history.Count - 1;
        NotifyHistoryAvailabilityChanged();
    }

    private UiSnapshot CaptureState() => new(
        CurrentPage,
        CurrentModal == RelayModal.ConfirmDeleteMod && IsRestartModConfirmation
            ? RelayModal.None
            : CurrentModal,
        SelectedSettingsCategory,
        IsPlatformDropdownOpen,
        SelectedGame?.Id,
        _optionsGameId,
        _editingGameId,
        _draftId,
        _sourceAppId,
        _matchedCatalogGame,
        CatalogStatus,
        _manualIconSelected,
        _manualGameFieldsChanged,
        GameName,
        GameInstallPath,
        GamePlatform,
        GameExecutablePath,
        GameVersion,
        GameIconPath,
        GameDetectionStatus,
        DropPreviewMessage,
        [.. ModPreviewItems]);

    private void RestoreState(UiSnapshot state)
    {
        _isChangingUiState = true;
        try
        {
            CurrentPage = state.Page;
            CurrentModal = state.Modal;
            SelectedSettingsCategory = state.SettingsCategory;
            IsPlatformDropdownOpen = state.IsPlatformDropdownOpen;
            SelectedGame = state.SelectedGameId is { } id
                ? Games.FirstOrDefault(game => game.Id == id)
                : null;
            _editingGameId = state.EditingGameId;
            _draftId = state.DraftId;
            _sourceAppId = state.SourceAppId;
            _matchedCatalogGame = state.MatchedCatalogGame;
            OnPropertyChanged(nameof(IsCatalogGameMatched));
            CatalogStatus = state.CatalogStatus;
            _manualIconSelected = state.ManualIconSelected;
            _manualGameFieldsChanged = state.ManualGameFieldsChanged;
            GameName = state.GameName;
            GameInstallPath = state.GameInstallPath;
            GamePlatform = state.GamePlatform;
            GameExecutablePath = state.GameExecutablePath;
            GameVersion = state.GameVersion;
            GameIconPath = state.GameIconPath;
            GameDetectionStatus = state.GameDetectionStatus;
            DropPreviewMessage = state.DropPreviewMessage;
            SetGameOptions(state.OptionsGameId);
            ModPreviewItems.Clear();
            foreach (var item in state.ModPreviewItems)
            {
                ModPreviewItems.Add(item);
            }

            OnPropertyChanged(nameof(HasModPreviewItems));
        }
        finally
        {
            _isChangingUiState = false;
        }
    }

    partial void OnCurrentPageChanged(RelayPage value)
    {
        if (IsLibraryVisibleOrModLibrary)
            StartModScanMonitor(SelectedGame);
        else
            StopModScanMonitor();

        if (value == RelayPage.ModLibrary)
            StartRunningGameMonitor();
        else
            StopRunningGameMonitor();

        if (value != RelayPage.ModLibrary && SelectedModCard is { IsOptionsOpen: true } modCard)
            CloseModOptions(modCard);
        if (value != RelayPage.ModLibrary && SelectedBag is { IsOptionsOpen: true } bag)
            CloseBagOptions(bag);
        OnPropertyChanged(nameof(GameArtworkOpacity));
        RefreshGameArtwork();
    }

    partial void OnSelectedGameChanged(GameCardViewModel? value)
    {
        RefreshGameArtwork();
        if (IsLibraryVisibleOrModLibrary)
            StartModScanMonitor(value);
        else
            StopModScanMonitor();

        if (CurrentPage == RelayPage.ModLibrary)
            StartRunningGameMonitor();
        else
            StopRunningGameMonitor();

        if (value is null)
        {
            Interlocked.Increment(ref _compatibilityPulseVersion);
            SetCompatibilityDisplay(null);
            return;
        }

        if (_compatibilityRecords.TryGetValue(value.Id, out var cached))
            SetCompatibilityDisplay(cached);
        else
            SetCompatibilityDisplay(null);
        _ = LoadSelectedCompatibilityAsync(value);
    }

    partial void OnDropPreviewMessageChanged(string value) => UpdateCurrentHistoryState();
    partial void OnModSearchTextChanged(string value) => ApplyModSearch();

    private void ApplyModSearch()
    {
        var search = ModSearchText.Trim();
        var next = _allModCards
            .Where(mod => string.IsNullOrWhiteSpace(search)
                || mod.Name.Contains(search, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var nextIds = next.Select(mod => mod.Id).ToHashSet();
        for (var index = ModLibraryItems.Count - 1; index >= 0; index--)
            if (!nextIds.Contains(ModLibraryItems[index].Id))
                ModLibraryItems.RemoveAt(index);
        for (var index = 0; index < next.Length; index++)
        {
            var mod = next[index];
            var currentIndex = -1;
            for (var candidate = index; candidate < ModLibraryItems.Count; candidate++)
            {
                if (ModLibraryItems[candidate].Id == mod.Id)
                {
                    currentIndex = candidate;
                    break;
                }
            }
            if (currentIndex < 0)
                ModLibraryItems.Insert(index, mod);
            else if (currentIndex != index)
            {
                ModLibraryItems.RemoveAt(currentIndex);
                ModLibraryItems.Insert(index, mod);
            }
        }
        OnPropertyChanged(nameof(IsModLibraryEmpty));
        OnPropertyChanged(nameof(IsModSearchEmpty));
        OnPropertyChanged(nameof(ModSearchEmptyMessage));
    }

    private void UpdateCurrentHistoryState()
    {
        if (!_isChangingUiState && _history.Count > 0)
        {
            _history[_historyIndex] = CaptureState();
        }
    }

    private void NotifyHistoryAvailabilityChanged()
    {
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
    }

    private sealed record UiSnapshot(
        RelayPage Page,
        RelayModal Modal,
        string SettingsCategory,
        bool IsPlatformDropdownOpen,
        Guid? SelectedGameId,
        Guid? OptionsGameId,
        Guid? EditingGameId,
        Guid DraftId,
        string? SourceAppId,
        CatalogGame? MatchedCatalogGame,
        string CatalogStatus,
        bool ManualIconSelected,
        bool ManualGameFieldsChanged,
        string GameName,
        string GameInstallPath,
        string GamePlatform,
        string GameExecutablePath,
        string GameVersion,
        string? GameIconPath,
        string GameDetectionStatus,
        string DropPreviewMessage,
        string[] ModPreviewItems);
}
