using Relay.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Relay.App.ViewModels;

public sealed partial class ModCardViewModel(Mod mod) : ObservableObject
{
    public Mod Model { get; private set; } = mod;
    [ObservableProperty]
    private Guid _id = mod.Id;
    [ObservableProperty]
    private string _name = mod.Name;
    [ObservableProperty]
    private long _archiveSize = mod.ArchiveSize;
    [ObservableProperty]
    private string _format = mod.Format;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCompatibilityMessage))]
    private string _modType = mod.ModType;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActiveAndRunning))]
    [NotifyPropertyChangedFor(nameof(StatusKind))]
    [NotifyPropertyChangedFor(nameof(IsStatusActive))]
    [NotifyPropertyChangedFor(nameof(IsStatusRunning))]
    [NotifyPropertyChangedFor(nameof(IsStatusInactive))]
    [NotifyPropertyChangedFor(nameof(IsStatusDisabled))]
    [NotifyPropertyChangedFor(nameof(IsStatusError))]
    [NotifyPropertyChangedFor(nameof(StatusLabel))]
    [NotifyPropertyChangedFor(nameof(HasCompatibilityMessage))]
    [NotifyPropertyChangedFor(nameof(HasReadyIcon))]
    [NotifyPropertyChangedFor(nameof(HasDownloadIcon))]
    [NotifyPropertyChangedFor(nameof(HasRepairIcon))]
    private string _status = mod.Status;
    [ObservableProperty]
    private string _sizeLabel = mod.ArchiveSize >= 1024 * 1024
        ? $"{mod.ArchiveSize / 1024d / 1024d:0.0} MB"
        : $"{Math.Max(1, mod.ArchiveSize / 1024d):0} KB";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusLabel))]
    [NotifyPropertyChangedFor(nameof(HasCompatibilityMessage))]
    private string? _errorMessage = mod.ErrorMessage;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OptionsZIndex))]
    private bool _isOptionsOpen;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActiveAndRunning))]
    [NotifyPropertyChangedFor(nameof(StatusKind))]
    [NotifyPropertyChangedFor(nameof(IsStatusActive))]
    [NotifyPropertyChangedFor(nameof(IsStatusRunning))]
    private bool _isGameRunning;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusKind))]
    private bool _isFocused;

    [ObservableProperty]
    private double _focusBlurRadius;
    [ObservableProperty]
    private double _focusOpacity = 1;

    [ObservableProperty]
    private bool _hasPreviousVersionToRestore;

    [ObservableProperty]
    private bool _isPreviousVersionRestoreRunning;

    public int OptionsZIndex => IsOptionsOpen ? 20 : 0;
    public string StatusKind => Status switch
    {
        "AKTYWNY" when IsGameRunning => "running",
        "AKTYWNY" => "active",
        "NIEZAINSTALOWANY" => "inactive",
        "WYŁĄCZONY" => "disabled",
        "BŁĄD" => "error",
        "INSTALOWANIE" => "working",
        _ => "inactive"
    };
    public bool IsActiveAndRunning =>
        IsGameRunning && string.Equals(Status, "AKTYWNY", StringComparison.OrdinalIgnoreCase);
    public bool IsStatusActive =>
        StatusKind == "active";
    public bool IsStatusRunning =>
        StatusKind == "running";
    public bool IsStatusInactive =>
        StatusKind == "inactive";
    public bool IsStatusDisabled =>
        StatusKind == "disabled";
    public bool IsStatusError =>
        StatusKind == "error";
    public bool HasReadyIcon => StatusKind is "active" or "running";
    public bool HasRepairIcon => StatusKind is "disabled" or "error";
    public bool HasDownloadIcon => !HasReadyIcon && !HasRepairIcon;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusLabel))]
    private string? _activationBlock;

    public void SetActivationBlock(string? reason) => ActivationBlock = reason;

    public string StatusLabel => ActivationBlock ?? (StatusKind switch
    {
        "active" or "running" => "WSZYSTKO GRA",
        "inactive" => "NIEZAINSTALOWANY",
        "disabled" => "WYŁĄCZONY",
        "error" when !string.IsNullOrWhiteSpace(ErrorMessage) => $"BŁĄD: {ErrorMessage}",
        "error" => "BŁĄD",
        "working" => "INSTALOWANIE",
        _ => Status
    });
    public bool HasCompatibilityMessage =>
        ModType.StartsWith("BepInEx", StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(ErrorMessage);

    public string ModelStatus
    {
        get => Status;
        set
        {
            var updated = Model with { Status = value };
            Update(updated);
        }
    }

    public void Update(Mod mod)
    {
        ActivationBlock = null;
        Model = mod;
        Id = mod.Id;
        Name = mod.Name;
        ArchiveSize = mod.ArchiveSize;
        Format = mod.Format;
        ModType = mod.ModType;
        Status = mod.Status;
        ErrorMessage = mod.ErrorMessage;
        SizeLabel = mod.ArchiveSize >= 1024 * 1024
            ? $"{mod.ArchiveSize / 1024d / 1024d:0.0} MB"
            : $"{Math.Max(1, mod.ArchiveSize / 1024d):0} KB";
    }
}
