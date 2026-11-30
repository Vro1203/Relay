using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Relay.Core.Models;

namespace Relay.App.ViewModels;

public sealed partial class GameCardViewModel : ObservableObject
{
    private Bitmap? _icon;
    private bool _iconLoaded;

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
    public bool HasIcon => !string.IsNullOrWhiteSpace(IconPath) && File.Exists(IconPath);
    public bool HasBanner => Banner is not null;
    public bool IsUnrealEngine => string.Equals(EngineStatus, "UE", StringComparison.OrdinalIgnoreCase);
    public bool IsGodotEngine => string.Equals(EngineStatus, "GE", StringComparison.OrdinalIgnoreCase);
    public bool IsUnknownEngine => !IsUnrealEngine && !IsGodotEngine;

    public Bitmap? Icon
    {
        get
        {
            if (_iconLoaded)
            {
                return _icon;
            }

            _iconLoaded = true;
            if (HasIcon)
            {
                using var stream = File.OpenRead(IconPath!);
                _icon = new Bitmap(stream);
            }

            return _icon;
        }
    }

    public void Update(Game game)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (Model is not null &&
            (!string.Equals(Model.SourceAppId, game.SourceAppId, StringComparison.Ordinal) ||
             !string.Equals(Model.Platform, game.Platform, StringComparison.OrdinalIgnoreCase)))
        {
            Banner?.Dispose();
            Banner = null;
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
        _icon?.Dispose();
        _icon = null;
        _iconLoaded = false;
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
