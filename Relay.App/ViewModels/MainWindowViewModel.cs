using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using System.Globalization;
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
    ConfirmDelete,
    ConfirmDeleteMod,
    ConfirmDependentModOperation,
    LoadOrderResult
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
    public bool IsRead { get; init; }
    public DependencyNotification? Dependency { get; init; }
    public bool IsDependencyNotification => Dependency is not null;
    public string ContextSummary => Dependency is { } dependency
        ? $"{dependency.GameName} · {dependency.ModName}"
        : string.IsNullOrWhiteSpace(ModName) ? CreatedAt.ToString("g") : ModName;
    public string WhatHappened => (Dependency is { IsActive: false } ? "Wcześniejsze zgłoszenie: " : string.Empty)
        + (Dependency?.LoadOrderIssue is { } issue
        ? DescribeLoadOrderIssue(issue.Kind)
        : Dependency?.Result is { } result
            ? result.Kind == ModDependencyKind.Analysis
                ? $"Analiza zależności: {DescribeAnalysisStatus(result.AnalysisStatus).ToLowerInvariant()}."
                : result.Status switch
                {
                    ModDependencyCheckStatus.Missing => $"Brakuje wymaganej zależności: {result.TargetIdentifier ?? DescribeDependencyTarget(result.TargetKind)}.",
                    ModDependencyCheckStatus.Disabled => $"Wymagana zależność jest wyłączona: {result.TargetIdentifier ?? DescribeDependencyTarget(result.TargetKind)}.",
                    ModDependencyCheckStatus.VersionMismatch => $"Wersja zależności nie spełnia zadeklarowanego wymagania: {result.TargetIdentifier ?? DescribeDependencyTarget(result.TargetKind)}.",
                    ModDependencyCheckStatus.OptionalMissing => $"Opcjonalna zależność jest niedostępna: {result.TargetIdentifier ?? DescribeDependencyTarget(result.TargetKind)}.",
                    ModDependencyCheckStatus.Conflict => $"Deklaracje wskazują konflikt: {result.TargetIdentifier ?? DescribeDependencyTarget(result.TargetKind)}.",
                    ModDependencyCheckStatus.Ambiguous => "Nie udało się jednoznacznie ustalić wymaganej zależności.",
                    ModDependencyCheckStatus.Satisfied => "Sprawdzone wymaganie jest spełnione.",
                    _ => "Dostępne informacje nie pozwalają potwierdzić zależności."
                }
            : Message);
    public string RecommendedAction
    {
        get
        {
            if (Dependency is { IsActive: false })
                return "Ten zapis powiadomienia jest nieaktywny. Uruchom CHECK, aby sprawdzić aktualny stan modów.";
            if (Dependency?.LoadOrderIssue is { } issue)
                return issue.Action;
            if (Dependency?.Result is { } result)
            {
                return result.Status switch
                {
                    ModDependencyCheckStatus.Missing =>
                        "Sprawdź wymagania moda i dostępność wskazanej zależności. Dodawaj pliki tylko z zaufanego źródła i po kontroli SHIELD, a następnie uruchom CHECK.",
                    ModDependencyCheckStatus.Disabled =>
                        "Sprawdź wskazaną zależność i rozważ jej włączenie przez Relay. Następnie uruchom CHECK; nie omijaj kontroli SHIELD ani zabezpieczeń aktywacji.",
                    ModDependencyCheckStatus.VersionMismatch =>
                        "Porównaj wymaganą i wykrytą wersję. Sprawdź dokumentację moda, wybierz zgodną wersję i ponownie uruchom CHECK.",
                    ModDependencyCheckStatus.OptionalMissing =>
                        "Opcjonalny element nie jest wymagany do spełnienia zależności. Sprawdź dokumentację, jeśli potrzebujesz jego dodatkowych funkcji.",
                    ModDependencyCheckStatus.Conflict =>
                        "Sprawdź deklarowane niezgodności i rozważ wyłączenie jednego z kolidujących modów. Potwierdź nowy stan przez CHECK.",
                    _ => "Uruchom CHECK i sprawdź metadane oraz dokumentację moda. Brak potwierdzenia nie oznacza zgodności ani niezgodności."
                };
            }
            if (IsVirusNotification)
                return "Nie uruchamiaj ani nie przywracaj podejrzanych plików. Sprawdź historię ochrony Windows i źródło moda. Jeśli przywracanie jest dostępne, PRZYWRÓĆ prowadzi do ręcznej decyzji w Windows, nie do automatycznej instalacji.";
            if (CanRecoverDeployment)
                return "Zamknij grę i użyj NAPRAW. Relay sprawdzi rejestr i kopię oryginału; nie nadpisze nieznanej lub zmodyfikowanej zawartości.";
            if (VerificationCode == "SafeScanRecovery")
                return "Sprawdź stan odzyskiwania Safe Scan. Nie rozpoczynaj kolejnego SCAN lub CHECK i nie zmieniaj plików gry, dopóki przyczyna przerwania nie zostanie wyjaśniona.";
            if (Title == "BŁĄD INSTALACJI")
                return ThreatNames;
            return "Sprawdź poniższe informacje i szczegóły źródłowe. Przy błędzie operacji sprawdź dostęp do plików, wolne miejsce i dziennik Relay; nie nadpisuj plików ręcznie.";
        }
    }
    public string UsefulInformation => string.Join(Environment.NewLine, new[]
    {
        $"Zarejestrowano: {CreatedAt:g}",
        Dependency is { } dependency
            ? $"Gra: {dependency.GameName}\nMod: {dependency.ModName}\nStan powiadomienia: {(dependency.IsActive ? "aktywne" : "nieaktywne")}"
            : string.IsNullOrWhiteSpace(ModName) ? null : $"Mod: {ModName}",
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
        IsVirusNotification ? $"Poziom zagrożenia podany przez Defendera: {Severity}" : null,
        IsVirusNotification ? $"Rozpoznane zagrożenia: {ThreatNames}" : null,
        IsVirusNotification ? $"Działanie Defendera: {DefenderAction}" : null,
        IsVirusNotification ? $"Powód podany przez Defendera: {Reason}" : null,
        IsVirusNotification && CanRestore ? "Defender zgłosił przeniesienie do kwarantanny. Przywracanie jest ryzykowne." : null,
        IsVirusNotification && !string.IsNullOrWhiteSpace(FileName) ? $"Plik: {FileName}" : null,
        Title == "BŁĄD INSTALACJI" ? $"Stan przywracania plików: {DefenderAction}" : null,
        "Przeczytanie lub zignorowanie powiadomienia nie naprawia problemu i nie zmienia plików."
    }.OfType<string>());
    public string DiagnosticDetails => Dependency is not null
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
            IsVirusNotification ? $"Treść zgłoszenia: {Message}" : null,
            IsVirusNotification ? $"Uzasadnienie z raportu: {Reason}" : null,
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
            }.OfType<string>());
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
    private readonly SemaphoreSlim _dependencyNotificationRefreshLock = new(1, 1);
    private readonly IModWarehouseService? _modWarehouse;
    private readonly IRelayShieldService? _relayShield;
    private readonly ISafeScanService? _safeScan;
    private readonly IModShieldResults? _modShieldResults;
    private readonly IModLoaderService? _modLoaderService;
    private readonly IRunningGameDetector? _runningGameDetector;
    private readonly IGameBackupService? _gameBackups;
    private readonly IBackgroundVerificationService? _backgroundVerification;
    private readonly IGameOperationState? _gameOperations;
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
    private volatile bool _isBackgroundVerificationStopped;
    private readonly ConcurrentDictionary<string, byte> _backgroundVerificationNotificationKeys =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _dependencyCheckNotificationKeys =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, byte> _installRecoveryNotificationKeys = new();
    private readonly ConcurrentDictionary<Guid, ModCompatibilityRecord> _compatibilityRecords = new();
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
    [NotifyPropertyChangedFor(nameof(IsAddGameModalOpen))]
    [NotifyPropertyChangedFor(nameof(IsAddModModalOpen))]
    [NotifyPropertyChangedFor(nameof(IsEditGameModalOpen))]
    [NotifyPropertyChangedFor(nameof(IsDeleteConfirmationOpen))]
    [NotifyPropertyChangedFor(nameof(IsDeleteModConfirmationOpen))]
    [NotifyPropertyChangedFor(nameof(IsLoadOrderModalOpen))]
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
    private RelayNotification? _selectedNotification;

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
    [NotifyPropertyChangedFor(nameof(HasFileManagementError))]
    private string _fileManagementError = string.Empty;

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
        IModCompatibilityService? modCompatibilityService = null)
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
        _dependencyNotifications = dependencyNotifications;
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
        CatalogSuggestions = [];
        CatalogSuggestions.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasCatalogSuggestions));
        Notifications.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasNotifications));
            OnPropertyChanged(nameof(UnreadNotificationCount));
            OnPropertyChanged(nameof(HasUnreadNotifications));
        };
        _history.Add(CaptureState());
    }

    public void SetNotificationsOpen(bool isOpen)
    {
        IsNotificationsOpen = isOpen;
        if (!isOpen && !IsDeploymentRecoveryConfirmationOpen)
        {
            SelectedNotification = null;
            IsRestoreConfirmationOpen = false;
        }
        OnPropertyChanged(nameof(IsThreatDetailsVisible));
        OnPropertyChanged(nameof(LibraryMenuBlurRadius));
        OnPropertyChanged(nameof(AmbientBlurRadius));
    }

    [RelayCommand]
    private void SelectNotification(RelayNotification notification)
    {
        IsDependencyDetailsExpanded = false;
        if (!notification.IsRead && !notification.IsDependencyNotification)
            notification = MarkLocalNotificationRead(notification);
        SelectedNotification = notification;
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

    [RelayCommand]
    private Task IgnoreNotificationAsync(RelayNotification notification) =>
        MarkNotificationReadAsync(notification);

    private async Task<bool> MarkNotificationReadAsync(RelayNotification notification)
    {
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
                    "Inna operacja dla tej gry jest już w toku. Ponów odzyskiwanie po jej zakończeniu.");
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
    public ObservableCollection<CatalogSuggestionViewModel> CatalogSuggestions { get; }
    public ObservableCollection<RelayNotification> Notifications { get; } = [];
    public ObservableCollection<LoadOrderDisplayMod> LoadOrderModalMods { get; } = [];
    public bool HasNotifications => Notifications.Count > 0;
    public int UnreadNotificationCount => Notifications.Count(notification => !notification.IsRead);
    public bool HasUnreadNotifications => UnreadNotificationCount > 0;
    public bool IsThreatDetailsVisible => SelectedNotification is not null;
    public bool HasCatalogSuggestions => CatalogSuggestions.Count > 0;
    public bool IsCatalogGameMatched => _matchedCatalogGame is not null;
    public IReadOnlyList<string> PlatformOptions { get; }
    public IReadOnlyList<string> SettingsCategoryOptions { get; }
    public bool HasModPreviewItems => ModPreviewItems.Count > 0;
    public bool IsGameLibraryEmpty => Games.Count == 0;
    public bool IsLibraryVisible => CurrentPage == RelayPage.GameLibrary;
    public bool IsModLibraryVisible => CurrentPage == RelayPage.ModLibrary;
    public double GameArtworkOpacity => IsModLibraryVisible && GameArtworkImage is not null ? 1 : 0;
    public bool IsLibraryVisibleOrModLibrary =>
        CurrentPage is RelayPage.GameLibrary or RelayPage.ModLibrary;
    public bool IsSettingsVisible => CurrentPage == RelayPage.Settings;
    public bool IsAddGameModalOpen => CurrentModal == RelayModal.AddGame;
    public bool IsAddModModalOpen => CurrentModal == RelayModal.AddMod;
    public bool IsEditGameModalOpen => CurrentModal == RelayModal.EditGame;
    public bool IsDeleteConfirmationOpen => CurrentModal == RelayModal.ConfirmDelete;
    public bool IsLoadOrderModalOpen => CurrentModal == RelayModal.LoadOrderResult;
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
    public bool IsOverlayHitTestVisible =>
        IsAnyModalOpen || IsRestoreConfirmationOpen || IsDeploymentRecoveryConfirmationOpen;
    public string LoaderConfirmationActionText =>
        IsLoaderReplacementConfirmation ? "Zastąp pliki" : "Pobierz i zainstaluj";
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
        _ => "Brak aktywnych zadań"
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
            if (_gameBackups is not null)
                await _gameBackups.EnsureGameFolderAsync(game, cancellationToken);
            var card = new GameCardViewModel(game);
            Games.Add(card);
        }
        await LoadSavedCompatibilityRecordsAsync(storedGames, cancellationToken);
        if (_dependencyNotifications is not null)
            await ApplyDependencyNotificationsAsync(cancellationToken);
        if (_hasBannerHost)
            LoadGameBanners(_bannerCancellationToken);

        if (_modWarehouse is not null && _modRepository is not null)
        {
            var storedMods = new List<Mod>();
            foreach (var game in storedGames)
            {
                storedMods.AddRange(await _modRepository.GetByGameAsync(game.Id, cancellationToken));
                _modWarehouse.EnsureGameFolder(game);
            }
            _ = MigrateModWarehouseAsync(storedMods, cancellationToken);
        }

        if (_engineDetector is not null)
            _ = RefreshEngineStatusesAsync(storedGames, cancellationToken);
        Task safeScanRecovery = Task.CompletedTask;
        if (_safeScan is not null
            && !storedGames.Any(game => IsGameProcessRunning(game)))
        {
            safeScanRecovery = RecoverSafeScanAsync(cancellationToken);
        }
        var startupRecovery = RecoverInstallationTransactionsAfterStartupAsync(
            safeScanRecovery,
            cancellationToken);
        _ = StartBackgroundVerificationAfterStartupAsync(startupRecovery, cancellationToken);
    }

    private async Task RecoverInstallationTransactionsAfterStartupAsync(
        Task safeScanRecovery,
        CancellationToken cancellationToken)
    {
        await safeScanRecovery;
        if (_modLibraryService is null)
            return;

        try
        {
            var results = await _modLibraryService.RecoverInterruptedInstallsAsync(cancellationToken);
            foreach (var result in results)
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
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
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
                    + $"Szczegóły: {exception.Message} Zamknij uruchomione gry, sprawdź dostęp do plików "
                    + "i ponownie uruchom Relay. Nie zmieniaj ręcznie plików wskazanych w powiadomieniu.",
                rollbackCompleted: false,
                CancellationToken.None);
        }
    }

    private async Task RecoverSafeScanAsync(CancellationToken cancellationToken)
    {
        if (_safeScan is null)
            return;
        try
        {
            await _safeScan.RecoverInterruptedSessionsAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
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
                await ApplyBackgroundCompatibilityResultsAsync(result.CompatibilityResults);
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
                    await _dependencyNotifications.RefreshBackgroundAsync(cancellationToken);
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
                $"{issue.GameName}: {issue.Description}",
                DateTimeOffset.Now)
            {
                VerificationGameId = issue.GameId,
                VerificationModId = issue.ModId,
                VerificationCode = issue.Code,
                VerificationPath = issue.Path
            };
            await RunOnUiThreadAsync(() =>
            {
                if (cancellationToken.IsCancellationRequested)
                    return;
                Notifications.Insert(0, notification);
                LatestNotification = notification;
            });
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
        CancellationToken cancellationToken)
    {
        if (_dependencyNotifications is not null)
        {
            await _dependencyNotifications.SynchronizeAsync(game, mods, records, cancellationToken);
            await ApplyDependencyNotificationsAsync(cancellationToken);
            return;
        }
        var modsById = mods.ToDictionary(mod => mod.Id);
        var activeKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!modsById.TryGetValue(record.SourceModId, out var mod)
                || !mod.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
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
            var notification = new RelayNotification(
                "Problem z zależnościami",
                $"{game.Name} · {mod.Name}{Environment.NewLine}{details}",
                DateTimeOffset.Now)
            {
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

    private static RelayNotification CreateDependencyNotification(DependencyNotification item)
    {
        var severity = item.Severity switch
        {
            DependencyNotificationSeverity.High => "Duży",
            DependencyNotificationSeverity.Medium => "Średni",
            DependencyNotificationSeverity.Low => "Mały",
            _ => "Nieznany"
        };
        if (item.LoadOrderIssue is { } issue)
        {
            return new RelayNotification(
                item.IsActive ? "Kolejność ładowania · " + severity : "Kolejność ładowania · rozwiązano",
                $"{item.GameName}\n{issue.Reason}",
                item.UpdatedAt)
            {
                IsRead = item.IsRead,
                Dependency = item,
                VerificationGameId = item.GameId,
                VerificationModId = item.ModId,
                VerificationCode = "LoadOrder"
            };
        }

        var result = item.Result
            ?? throw new InvalidDataException("Powiadomienie zależności nie zawiera wyniku ani diagnostyki kolejności.");
        var target = result.TargetIdentifier
            ?? (result.Kind == ModDependencyKind.GameVersion ? "Wersja gry" : "Nie ustalono");
        return new RelayNotification(
            item.IsActive ? "Zależności · " + severity : "Zależności · rozwiązano",
            result.Kind == ModDependencyKind.Analysis
                ? $"{item.GameName} · {item.ModName}\n{RelayNotification.DescribeAnalysisStatus(result.AnalysisStatus)}."
                    + (item.IsActive ? " Nie można potwierdzić zależności." : " Analizę zweryfikowano ponownie.")
                : $"{item.GameName} · {item.ModName}\n"
                    + $"{RelayNotification.DescribeDependencyStatus(result.Status)}: {target}.",
            item.UpdatedAt)
        {
            IsRead = item.IsRead,
            Dependency = item,
            VerificationGameId = item.GameId,
            VerificationModId = item.ModId,
            VerificationCode = "DependencyCheck"
        };
    }

    public void StopBackgroundVerification()
    {
        _isBackgroundVerificationStopped = true;
        _backgroundVerificationCancellation?.Cancel();
        _backgroundVerificationCancellation?.Dispose();
        _backgroundVerificationCancellation = null;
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

    private async Task MigrateModWarehouseAsync(
        IReadOnlyCollection<Mod> mods,
        CancellationToken cancellationToken)
    {
        if (_modWarehouse is null || _modRepository is null)
            return;
        try
        {
            var migrated = await _modWarehouse.MigrateAsync(Games.Select(card => card.Model).ToList(), mods, cancellationToken);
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
            DropPreviewMessage = "ZIP · RAR · 7Z · PCK · pliki · foldery";
            CurrentModal = RelayModal.AddMod;
            IsPlatformDropdownOpen = false;
        });
    }

    [RelayCommand]
    private async Task OpenModLibraryAsync(GameCardViewModel game)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (!game.IsUnrealEngine && !game.IsGodotEngine && !game.IsUnityEngine)
            return;

        SelectedGame = game;
        ModSearchText = string.Empty;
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
        ApplyModSearch();
        RefreshRunningGameStates();
        ChangeUiState(() =>
        {
            SetGameOptions(null);
            CurrentPage = RelayPage.ModLibrary;
        });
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
                    "Inna operacja dla tej gry jest już w toku.",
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
                    "Inna operacja dla tej gry jest już w toku.",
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
                    "Inna operacja dla tej gry jest już w toku.",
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
                if (!await _modRepository.DeleteAsync(target.Id))
                    throw new InvalidOperationException("Wpis moda zniknął z repozytorium przed usunięciem.");
                targetDeleted = true;
                if (stagedArchive is not null)
                {
                    _modWarehouse.CommitStagedModDeletion(stagedArchive);
                    archiveCommitted = true;
                }

                _allModCards.RemoveAll(item => item.Id == target.Id);
                ModLibraryItems.Remove(target);
                if (_modShieldResults is not null)
                    _ = RefreshModScanAsync(game.Id);
                AddModOperationNotification(
                    activeDependents.Count > 0
                        ? "Usunięto mod i wyłączono zależne"
                        : "Usunięto mod",
                    game,
                    targetBefore,
                    "Usunięto wyłącznie wybrany mod; zależne mody zostały jedynie wyłączone.",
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

    private static bool IsPotentiallyDeployed(Mod mod) =>
        !mod.Status.Equals("NIEZAINSTALOWANY", StringComparison.OrdinalIgnoreCase)
        && !mod.Status.Equals("WYŁĄCZONY", StringComparison.OrdinalIgnoreCase);

    private void AddModOperationNotification(
        string title,
        Game? game,
        Mod mod,
        string reason,
        IEnumerable<string> affectedMods)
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
            LatestNotification = existing;
            return;
        }

        var notification = new RelayNotification(
            title,
            message,
            DateTimeOffset.UtcNow,
            mod.Name);
        Notifications.Insert(0, notification);
        LatestNotification = notification;
    }

    private bool TryBeginGameOperation(Guid gameId, out IDisposable? operation)
    {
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
            await RefreshModCompatibilityAsync(
                game,
                mods,
                records,
                staleIdentityModIds,
                CancellationToken.None);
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

    private async Task RefreshModCompatibilityAsync(
        Game game,
        IReadOnlyList<Mod> mods,
        IReadOnlyList<ModDependencyCheckRecord>? dependencyChecks,
        IReadOnlySet<Guid>? staleIdentityModIds,
        CancellationToken cancellationToken)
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
        CancellationToken cancellationToken = default)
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
            IsVirusNotification: true);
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
        CancellationToken cancellationToken)
    {
        var rollbackStatus = rollbackCompleted switch
        {
            true => "Rollback zakończony; poprzedni stan plików przywrócono.",
            false => "Rollback zablokowany lub nieukończony; pliki wymagają ręcznej kontroli.",
            _ => "Nie potwierdzono rollbacku; sprawdź stan gry i plików."
        };
        var notification = new RelayNotification(
            "BŁĄD INSTALACJI",
            message,
            DateTimeOffset.Now,
            string.IsNullOrWhiteSpace(modName) ? "Nieznany mod" : modName,
            "Instalacja moda",
            rollbackStatus,
            message,
            rollbackCompleted == true
                ? "Zalecane: sprawdź stan moda i ponów instalację. Jeśli problem wróci, sprawdź dostęp do plików, "
                    + "wolne miejsce oraz dziennik Relay."
                : "Zalecane: zamknij grę, nie nadpisuj wskazanych plików, sprawdź ich zawartość i backupy, "
                    + "a następnie ponów odzyskiwanie po usunięciu przyczyny.");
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
        DropPreviewMessage = $"{_pendingModArchivePaths.Count} archiwum(a) do importu";
        UpdateCurrentHistoryState();
    }

    [RelayCommand]
    private async Task ConfirmModImportAsync()
    {
        if (_pendingModArchivePaths.Count == 0)
        {
            DropPreviewMessage = "Najpierw wybierz ZIP, RAR lub 7Z.";
            return;
        }

        ChangeUiState(CloseModalCore);

        foreach (var archivePath in _pendingModArchivePaths.ToArray())
        {
            var imported = await ImportModArchiveAsync(archivePath);
            if (!imported)
                break;
        }

        _pendingModArchivePaths.Clear();
    }

    public async Task<bool> ImportModArchiveAsync(string archivePath)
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
            DropPreviewMessage = "Inna operacja dla tej gry jest już w toku.";
            return false;
        }
        using var operationLease = operation;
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
            await RefreshDependencyResultsAfterOperationAsync(game.Model);
            if (SelectedGame?.Id == game.Id)
            {
                _allModCards.Add(new ModCardViewModel(mod));
                ApplyModSearch();
            }
            if (_modShieldResults is not null && result.ArchiveScan is not null)
                await _modShieldResults.RecordAsync(mod, result.ArchiveScan, result.ExtractedScan);
            if (_modShieldResults is not null && SelectedGame?.Id == game.Id)
                _ = RefreshModScanAsync(mod.GameId);
            ModPreviewItems.Clear();
            ModPreviewItems.Add(mod.Name);
            OnPropertyChanged(nameof(HasModPreviewItems));
            DropPreviewMessage = $"{mod.Name} · {mod.Format} · {mod.ArchiveSize / 1024d / 1024d:0.0} MB"
                + (string.IsNullOrWhiteSpace(result.CompatibilityMessage)
                    ? string.Empty
                    : Environment.NewLine + result.CompatibilityMessage);
            await CompleteEngineOperationAsync();
            return true;
        }
        catch (Exception exception)
        {
            await _logger.WriteAsync("ERROR", $"Mod import Shield failure: {exception}");
            DropPreviewMessage = "BŁĄD: " + exception.Message;
            if (exception is RelayShieldThreatException threat)
            {
                await ShowShieldThreatAsync(threat.Message, threat.Scan, threat.ModName);
            }
            else if (exception.Message.Contains("SHIELD wykrył", StringComparison.OrdinalIgnoreCase))
            {
                await ShowShieldThreatAsync(exception.Message);
            }
            else
            {
                ResetEngineAfterFailure();
            }
            return false;
        }
    }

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
            VirusScanStatus = "Inna operacja dla tej gry jest już w toku";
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
            ShowLoadOrderError("Inna operacja dla tej gry jest już w toku.");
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
            const string error = "Inna operacja dla tej gry jest już w toku; CHECK nie został uruchomiony.";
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
                []);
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
                        []);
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
                var reasons = string.Join(
                    Environment.NewLine,
                    blockers.Select(result =>
                        $"- {result.TargetIdentifier ?? result.Kind.ToString()}: {result.Reason}"));
                AddModOperationNotification(
                    "Zablokowano aktywację moda",
                    game,
                    mod,
                    $"Potwierdzone wymagania nie są spełnione:{Environment.NewLine}{reasons}",
                    blockers
                        .Where(result => result.TargetModId.HasValue)
                        .Select(result => mods.FirstOrDefault(candidate => candidate.Id == result.TargetModId)?.Name)
                        .OfType<string>());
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
                []);
            return false;
        }
    }

    private static bool IsManagedLoaderMod(Mod mod) =>
        mod.ModType.StartsWith("Relay Managed Loader:", StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    private async Task InstallModAsync(ModCardViewModel modCard)
    {
        if (SelectedGame is null || _modLibraryService is null || _modRepository is null)
            return;

        var game = SelectedGame.Model;
        if (!TryBeginGameOperation(game.Id, out var operation))
        {
            AddModOperationNotification(
                "Operacja wstrzymana",
                game,
                modCard.Model,
                "Inna operacja dla tej gry jest już w toku.",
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
                    LoaderConfirmationTitle = $"Zainstalować {plan.Loader} {plan.Version}?";
                    LoaderConfirmationMessage =
                        $"{plan.Loader} zostanie pobrany z oficjalnego repozytorium dla gry {game.Name} i przeskanowany przez SHIELD. "
                        + $"Wykryto Unity {plan.UnityVersion}, {plan.Runtime}, {plan.Architecture}."
                        + (plan.ReplacesExistingLoader
                            ? Environment.NewLine + "Wykryto istniejący lub niekompletny loader; jego zastąpienie wymaga osobnego potwierdzenia plików."
                            : string.Empty);
                    LoaderExistingFilesText = string.Empty;
                    IsLoaderConfirmationOpen = true;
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
                "Inna operacja dla tej gry jest już w toku.");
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
            EngineProgress = 35;
            var result = await _modLoaderService.InstallAsync(
                game,
                modCard.Model,
                plan,
                IsLoaderReplacementConfirmation ? _pendingLoaderExistingFiles : [],
                cancellation.Token);
            if (result.RequiresFileReplacementConfirmation)
            {
                _pendingLoaderExistingFiles = result.ExistingFiles;
                IsLoaderReplacementConfirmation = true;
                IsLoaderConfirmationError = false;
                LoaderConfirmationTitle = "Potwierdź zastąpienie plików loadera";
                LoaderConfirmationMessage = result.ErrorMessage
                    ?? "Poniższe pliki gry zostaną zabezpieczone kopią zapasową przed zastąpieniem.";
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
            LoaderConfirmationMessage = "Relay anuluje operację loadera...";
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

        using var operation = _gameOperations?.BeginOperation(game.Id);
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
                    CancellationToken.None);
                await RefreshDependencyResultsAfterOperationAsync(game);
            }
            else
            {
                await CompleteEngineOperationAsync();
                if (result.Status.Equals("AKTYWNY", StringComparison.OrdinalIgnoreCase))
                    await RefreshDependencyResultsAfterOperationAsync(game);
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
                CancellationToken.None);
            await RefreshDependencyResultsAfterOperationAsync(game);
        }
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
                    "Inna operacja dla tej gry jest już w toku.",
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
        if (value != RelayPage.ModLibrary && SelectedModCard is { IsOptionsOpen: true } modCard)
            CloseModOptions(modCard);
        OnPropertyChanged(nameof(GameArtworkOpacity));
        RefreshGameArtwork();
    }

    partial void OnSelectedGameChanged(GameCardViewModel? value)
    {
        RefreshGameArtwork();
        StartModScanMonitor(value);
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
        ModLibraryItems.Clear();
        var search = ModSearchText.Trim();
        foreach (var mod in _allModCards.Where(mod =>
                     string.IsNullOrWhiteSpace(search)
                     || mod.Name.Contains(search, StringComparison.OrdinalIgnoreCase)))
        {
            ModLibraryItems.Add(mod);
        }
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
