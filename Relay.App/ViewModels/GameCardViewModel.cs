using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Relay.Core.Models;

namespace Relay.App.ViewModels;

public sealed partial class GameCardViewModel : ObservableObject
{
    private Bitmap? _icon;
    private bool _iconLoadAttempted;
    private bool _bannerLoadAttempted;

    public GameCardViewModel(Game game)
    {
        Update(game);
    }

    public Guid Id { get; private set; }
    public Game Model { get; private set; } = null!;

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _platform = string.Empty;

    [ObservableProperty]
    private string _installPath = string.Empty;

    [ObservableProperty]
    private string? _executablePath;

    [ObservableProperty]
    private string? _version;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Icon))]
    [NotifyPropertyChangedFor(nameof(HasIcon))]
    private string? _iconPath;

    [ObservableProperty]
    private int _modCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUnrealEngine))]
    private int _engineScore;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUnrealEngine))]
    private string _engineName = "Nieznany";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUnrealEngine))]
    [NotifyPropertyChangedFor(nameof(IsUnityEngine))]
    [NotifyPropertyChangedFor(nameof(IsGodotEngine))]
    [NotifyPropertyChangedFor(nameof(IsUnknownEngine))]
    private string _engineStatus = "NK";

    [ObservableProperty]
    private bool _isLocationMissing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OptionsZIndex))]
    [NotifyPropertyChangedFor(nameof(OptionsMenuOpacity))]
    private bool _isOptionsOpen;

    [ObservableProperty]
    private bool _isFocusCard;

    [ObservableProperty]
    private double _focusBlurRadius;

    [ObservableProperty]
    private double _focusOpacity = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBanner))]
    private Bitmap? _banner;

    public int OptionsZIndex => IsOptionsOpen ? 20 : 0;
    public double OptionsMenuOpacity => IsOptionsOpen ? 1 : 0;
    public bool HasIcon => _icon is not null;
    public bool HasBanner => Banner is not null;
    public bool IsUnrealEngine => string.Equals(EngineStatus, "UE", StringComparison.OrdinalIgnoreCase);
    public bool IsGodotEngine => string.Equals(EngineStatus, "GE", StringComparison.OrdinalIgnoreCase);
    public bool IsUnityEngine => string.Equals(EngineStatus, "UN", StringComparison.OrdinalIgnoreCase);
    public bool IsUnknownEngine => !IsUnrealEngine && !IsGodotEngine && !IsUnityEngine;

    public Bitmap? Icon
        => _icon;

    public bool TryBeginIconLoad()
    {
        if (_iconLoadAttempted || _icon is not null || string.IsNullOrWhiteSpace(IconPath))
            return false;
        _iconLoadAttempted = true;
        return true;
    }

    public void SetIcon(Bitmap? icon)
    {
        if (ReferenceEquals(_icon, icon))
            return;
        _icon?.Dispose();
        _icon = icon;
        OnPropertyChanged(nameof(Icon));
        OnPropertyChanged(nameof(HasIcon));
    }

    public bool TryBeginBannerLoad()
    {
        if (_bannerLoadAttempted || Banner is not null)
            return false;
        _bannerLoadAttempted = true;
        return true;
    }

    public void Update(Game game)
    {
        ArgumentNullException.ThrowIfNull(game);
        var bannerIdentityChanged = Model is not null &&
            (!string.Equals(Model.SourceAppId, game.SourceAppId, StringComparison.Ordinal) ||
             !string.Equals(Model.Platform, game.Platform, StringComparison.OrdinalIgnoreCase));
        var iconPathChanged = Model is not null &&
            !string.Equals(IconPath, game.IconPath, StringComparison.OrdinalIgnoreCase);
        if (bannerIdentityChanged)
        {
            Banner?.Dispose();
            Banner = null;
            _bannerLoadAttempted = false;
        }
        if (iconPathChanged)
        {
            SetIcon(null);
            _iconLoadAttempted = false;
        }
        Model = game;
        Id = game.Id;
        Name = game.Name;
        Platform = game.Platform;
        InstallPath = game.InstallPath;
        ExecutablePath = game.ExecutablePath;
        Version = game.Version;
        ModCount = game.ModCount;
        EngineScore = game.EngineScore;
        EngineName = game.EngineName;
        EngineStatus = game.EngineStatus;
        IconPath = game.IconPath;
        IsLocationMissing = !Directory.Exists(game.InstallPath) ||
                            (!string.IsNullOrWhiteSpace(game.ExecutablePath) &&
                             !File.Exists(game.ExecutablePath));
        OnPropertyChanged(nameof(Icon));
        OnPropertyChanged(nameof(HasIcon));
    }

    public void RefreshLocationAvailability()
    {
        IsLocationMissing = !Directory.Exists(InstallPath) ||
                            (!string.IsNullOrWhiteSpace(ExecutablePath) &&
                             !File.Exists(ExecutablePath));
    }
}
