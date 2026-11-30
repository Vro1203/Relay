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
    ConfirmDeleteMod
}

public enum RelayEngineState
{
    Idle,
    Working,
    Completed,
    Error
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
    bool CanRestore = false);

public sealed partial class MainWindowViewModel : ObservableObject
{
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
    private readonly IModWarehouseService? _modWarehouse;
    private readonly IRelayShieldService? _relayShield;
    private readonly ISafeScanService? _safeScan;
    private readonly IModShieldResults? _modShieldResults;
    private readonly IAppDataPaths _appDataPaths;
    private readonly IOperationLogger _logger;
    private readonly IErrorHandler _errorHandler;
    private readonly TimeSpan _demoTickInterval;
    private readonly TimeSpan _completionDisplayDuration;
    private readonly TimeSpan _idleReturnDelay;
    private readonly List<UiSnapshot> _history = [];
    private readonly List<ModCardViewModel> _allModCards = [];
    private readonly List<string> _pendingModArchivePaths = [];
    private DispatcherTimer? _runningGameTimer;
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
    private CancellationTokenSource? _pathDetectionCancellation;
    private CancellationTokenSource? _catalogCancellation;
    private CancellationToken _bannerCancellationToken;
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
    [NotifyPropertyChangedFor(nameof(GameModalTitle))]
    [NotifyPropertyChangedFor(nameof(GameSaveButtonText))]
    [NotifyPropertyChangedFor(nameof(IsAnyModalOpen))]
    [NotifyPropertyChangedFor(nameof(BackdropBlurRadius))]
    [NotifyPropertyChangedFor(nameof(AmbientBlurRadius))]
    [NotifyPropertyChangedFor(nameof(ModalOverlayOpacity))]
    private RelayModal _currentModal;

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
    private GameCardViewModel? _selectedGame;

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
    [NotifyPropertyChangedFor(nameof(HasNotifications))]
    private RelayNotification? _latestNotification;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsThreatDetailsVisible))]
    private RelayNotification? _selectedNotification;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModalOverlayOpacity))]
    [NotifyPropertyChangedFor(nameof(IsOverlayHitTestVisible))]
    private bool _isRestoreConfirmationOpen;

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
        IModShieldResults? modShieldResults = null)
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
        _modWarehouse = modWarehouse;
        _relayShield = relayShield;
        _safeScan = safeScan;
        _modShieldResults = modShieldResults;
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
        _history.Add(CaptureState());
    }

    public void SetNotificationsOpen(bool isOpen)
    {
        IsNotificationsOpen = isOpen;
        if (!isOpen)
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
        SelectedNotification = notification;
        if (notification.Title.Contains("zagrożenie", StringComparison.OrdinalIgnoreCase)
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
    private void OpenRestoreConfirmation()
    {
        if (SelectedNotification?.CanRestore != true)
            return;
        IsRestoreConfirmationOpen = true;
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
        OnPropertyChanged(nameof(HasNotifications));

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
    public bool HasNotifications => Notifications.Count > 0;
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
    public bool IsDeleteModConfirmationOpen => CurrentModal == RelayModal.ConfirmDeleteMod;
    public bool IsAnyModalOpen => CurrentModal != RelayModal.None;
    public bool IsOverlayHitTestVisible => IsAnyModalOpen || IsRestoreConfirmationOpen;
    public bool IsGameOptionsOpen => _optionsGameId is not null;
    public bool HasGameIconPreview => !string.IsNullOrWhiteSpace(GameIconPath) && File.Exists(GameIconPath);
    public bool IsEditingGame => _editingGameId.HasValue;
    public string GameModalTitle => IsEditingGame ? "Edytuj grę" : "Dodaj grę";
    public string GameSaveButtonText => IsEditingGame ? "Zapisz zmiany" : "Dodaj grę";
    public double LibraryMenuBlurRadius =>
        IsGameOptionsOpen || IsModOptionsOpen || IsNotificationsOpen ? 10 : 0;
    public double LibraryMenuOpacity => IsGameOptionsOpen || IsModOptionsOpen ? 0.58 : 1;
    public string DatabasePath => _appDataPaths.DatabasePath;
    public string GameIconsPath => _appDataPaths.GameIconsDirectory;
    public double NaviPanelHeight => IsNaviExpanded ? 92 : 32;
    public double BackdropBlurRadius => IsAnyModalOpen ? 10 : 0;
    public double AmbientBlurRadius => Math.Max(BackdropBlurRadius, Math.Max(NaviBackdropBlurRadius, LibraryMenuBlurRadius));
    public double ModalOverlayOpacity => IsAnyModalOpen || IsRestoreConfirmationOpen ? 1 : 0;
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
        RelayEngineState.Error => "THREAT",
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
            var card = new GameCardViewModel(game);
            Games.Add(card);
        }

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
        if (_safeScan is not null
            && !storedGames.Any(game => IsGameProcessRunning(game)))
        {
            _ = RecoverSafeScanAsync(cancellationToken);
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
        catch (Exception exception)
        {
            await _logger.WriteAsync(
                "ERROR",
                $"Safe Scan recovery failed: {exception}",
                cancellationToken);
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

    private void RefreshRunningGameStates()
    {
        if (SelectedGame is null)
        {
            foreach (var mod in ModLibraryItems)
                mod.IsGameRunning = false;
            return;
        }

        var isRunning = IsGameProcessRunning(SelectedGame.Model);
        foreach (var mod in ModLibraryItems)
            mod.IsGameRunning = isRunning;
    }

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
        _bannerCancellationToken = cancellationToken;
        foreach (var card in Games)
        {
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
            string.IsNullOrWhiteSpace(game.SourceAppId))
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
        if (!game.IsUnrealEngine && !game.IsGodotEngine)
            return;

        SelectedGame = game;
        ModSearchText = string.Empty;
        _allModCards.Clear();
        ModLibraryItems.Clear();
        if (_modRepository is not null)
        {
            var mods = await _modRepository.GetByGameAsync(game.Id);
            foreach (var mod in mods)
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
            if (modCard.Status == "AKTYWNY" && _modLibraryService is not null)
            {
                var disable = await _modLibraryService.DisableAsync(modCard.Model);
                if (disable.Status == "OSTRZEŻENIE")
                {
                    modCard.ErrorMessage = disable.ErrorMessage;
                    modCard.Update(modCard.Model with
                    {
                        Status = "OSTRZEŻENIE",
                        ErrorMessage = disable.ErrorMessage
                    });
                    await _modRepository.UpsertAsync(modCard.Model);
                    return;
                }
            }

            await _modRepository.DeleteAsync(modCard.Id);
            if (_modWarehouse is not null && SelectedGame is not null)
                _modWarehouse.DeleteMod(SelectedGame.Model, modCard.Model);
            _allModCards.Remove(modCard);
            ModLibraryItems.Remove(modCard);
            if (SelectedGame is not null && _modShieldResults is not null)
                _ = RefreshModScanAsync(SelectedGame.Id);
            SelectedModCard = null;
            ChangeUiState(() => CurrentModal = RelayModal.None);
        }
        catch (Exception exception)
        {
            modCard.ErrorMessage = exception.Message;
            modCard.Update(modCard.Model with
            {
                Status = "BŁĄD",
                ErrorMessage = exception.Message
            });
            await _modRepository.UpsertAsync(modCard.Model);
        }
    }

    [RelayCommand]
    private async Task ConfirmSelectedModActionAsync()
    {
        if (IsRestartModConfirmation)
            await RestartSelectedModAsync();
        else
            await DeleteSelectedModAsync();
    }

    [RelayCommand]
    private async Task RestartSelectedModAsync()
    {
        if (SelectedModCard is null || SelectedGame is null
            || _modLibraryService is null || _modRepository is null)
        {
            return;
        }
        var modCard = SelectedModCard;
        try
        {
            if (modCard.Status == "AKTYWNY")
            {
                var disable = await _modLibraryService.DisableAsync(modCard.Model);
                if (disable.Status == "OSTRZEŻENIE")
                {
                    modCard.ErrorMessage = disable.ErrorMessage;
                    modCard.Update(modCard.Model with
                    {
                        Status = "OSTRZEŻENIE",
                        ErrorMessage = disable.ErrorMessage
                    });
                    await _modRepository.UpsertAsync(modCard.Model);
                    CurrentModal = RelayModal.None;
                    return;
                }
            }

            var reset = modCard.Model with
            {
                Status = "NIEZAINSTALOWANY",
                CopiedFilesJson = null,
                BackupFilesJson = null,
                DeploymentFilesJson = null,
                DeploymentMethod = "Nieznana",
                ErrorMessage = null
            };
            await _modRepository.UpsertAsync(reset);
            modCard.Update(reset);
            SelectedModCard = null;
            CurrentModal = RelayModal.None;
        }
        catch (Exception exception)
        {
            modCard.ErrorMessage = exception.Message;
            modCard.Update(modCard.Model with
            {
                Status = "BŁĄD",
                ErrorMessage = exception.Message
            });
            await _modRepository.UpsertAsync(modCard.Model);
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
            scan?.WasQuarantined == true);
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
            OnPropertyChanged(nameof(HasNotifications));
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
        OnPropertyChanged(nameof(GameModalTitle));
        OnPropertyChanged(nameof(GameSaveButtonText));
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
                Status = "NIEZAINSTALOWANY"
            };
            await _modRepository.UpsertAsync(mod);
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
            DropPreviewMessage = $"{mod.Name} · {mod.Format} · {mod.ArchiveSize / 1024d / 1024d:0.0} MB";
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
        if (IsGameProcessRunning(game.Model))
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
    private async Task ReverifyActiveModsAsync()
    {
        if (SelectedGame is null || _modLibraryService is null || _modRepository is null)
            return;

        var activeMods = _allModCards
            .Where(card => card.Status == "AKTYWNY")
            .Select(card => card.Model)
            .ToList();

        SetEngineStage("PONOWNE WDRAŻANIE", "Weryfikuję aktywne mody wybranej gry.");
        var problems = new List<string>();
        var repaired = 0;
        for (var index = 0; index < activeMods.Count; index++)
        {
            var mod = activeMods[index];
            EngineProgress = activeMods.Count == 0
                ? 100
                : (int)Math.Round((index + 1) * 100d / activeMods.Count);
            var result = await _modLibraryService.VerifyAsync(
                mod,
                SelectedGame.InstallPath);
            if (!result.IsHealthy)
            {
                problems.Add(string.IsNullOrWhiteSpace(result.ErrorMessage)
                    ? $"{mod.Name}: nie udało się zweryfikować wdrożenia"
                    : $"{mod.Name}: {result.ErrorMessage}");
                continue;
            }
            repaired += result.RepairedPaths.Count;
        }

        if (problems.Count > 0)
        {
            var message = string.Join(Environment.NewLine, problems);
            ResetEngineAfterFailure();
            _engineTitleOverride = "BŁĄD WDRAŻANIA";
            _engineDescriptionOverride = message;
            OnPropertyChanged(nameof(EngineTitle));
            OnPropertyChanged(nameof(EngineDescription));
            return;
        }

        await CompleteEngineOperationAsync(completedTitle: "WSZYSTKO GRA");
    }

    [RelayCommand]
    private async Task InstallModAsync(ModCardViewModel modCard)
    {
        if (SelectedGame is null || _modLibraryService is null || _modRepository is null)
            return;
        modCard.ModelStatus = "INSTALOWANIE";
        try
        {
            EngineState = RelayEngineState.Working;
            EngineProgress = 35;
            var result = await _modLibraryService.InstallAsync(
                modCard.Model,
                SelectedGame.InstallPath,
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
                ResetEngineAfterFailure();
            else
                await CompleteEngineOperationAsync();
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
        }
    }

    [RelayCommand]
    private async Task DisableModAsync(ModCardViewModel modCard)
    {
        if (_modLibraryService is null || _modRepository is null)
            return;
        modCard.ModelStatus = "INSTALOWANIE";
        try
        {
            EngineState = RelayEngineState.Working;
            EngineProgress = 35;
            var result = await _modLibraryService.DisableAsync(modCard.Model);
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
            if (result.Status is "BŁĄD" or "OSTRZEŻENIE")
            {
                ResetEngineAfterFailure();
                _engineTitleOverride = result.Status == "OSTRZEŻENIE"
                    ? "OSTRZEŻENIE"
                    : "BŁĄD WYŁĄCZANIA";
                _engineDescriptionOverride = result.ErrorMessage
                    ?? "Nie potwierdzono własności wdrożenia.";
                OnPropertyChanged(nameof(EngineTitle));
                OnPropertyChanged(nameof(EngineDescription));
            }
            else
                await CompleteEngineOperationAsync();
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
