using CommunityToolkit.Mvvm.ComponentModel;
using Relay.Core.Models;

namespace Relay.App.ViewModels;

public sealed partial class BagModSelectionViewModel(
    Mod mod,
    bool isActive,
    string? savedVersion = null) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusLabel))]
    [NotifyPropertyChangedFor(nameof(IsStatusActive))]
    [NotifyPropertyChangedFor(nameof(IsStatusInactive))]
    private bool _isActive = isActive;

    public Guid ModId { get; } = mod.Id;
    public ModCardViewModel Icon { get; } = new(mod);
    public string Name { get; } = mod.Name;
    public string Version { get; } = string.IsNullOrWhiteSpace(mod.Version)
        ? "Wersja nieznana"
        : $"Wersja: {mod.Version}";
    public string SavedVersion { get; } = mod.Version ?? string.Empty;
    public bool WasVersionChanged =>
        savedVersion is not null
        && !string.Equals(savedVersion, mod.Version, StringComparison.Ordinal);
    public bool IsMissing { get; } = string.IsNullOrWhiteSpace(mod.ArchivePath)
        || !File.Exists(mod.ArchivePath);
    public bool IsStatusActive => IsActive;
    public bool IsStatusInactive => !IsActive;
    public string StatusLabel => IsActive ? "WŁĄCZONY" : "WYŁĄCZONY";
}
