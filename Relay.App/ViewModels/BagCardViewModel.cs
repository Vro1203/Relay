using CommunityToolkit.Mvvm.ComponentModel;
using Relay.Core.Models;

namespace Relay.App.ViewModels;

public sealed partial class BagCardViewModel(Bag bag) : ObservableObject
{
    public Bag Model { get; private set; } = bag;

    [ObservableProperty]
    private Guid _id = bag.Id;
    [ObservableProperty]
    private string _name = bag.Name;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveLabel))]
    private bool _isActive = bag.IsActive;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OnCount))]
    [NotifyPropertyChangedFor(nameof(OffCount))]
    [NotifyPropertyChangedFor(nameof(CountLabel))]
    private IReadOnlyList<BagModEntry> _mods = bag.Mods;
    [ObservableProperty]
    private bool _isOutOfSync = bag.IsOutOfSync;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OptionsZIndex))]
    private bool _isOptionsOpen;
    [ObservableProperty]
    private bool _isFocused;
    [ObservableProperty]
    private double _focusBlurRadius;
    [ObservableProperty]
    private double _focusOpacity = 1;

    public int OptionsZIndex => IsOptionsOpen ? 20 : 0;
    public int TotalCount => Mods.Count;
    public int OnCount => Mods.Count(mod => mod.IsActive);
    public int OffCount => Mods.Count(mod => !mod.IsActive);
    public string CountLabel => $"{TotalCount} MODów";
    public string ActiveLabel => IsActive ? "AKTYWNY" : "WYŁĄCZONY";
    public bool HasMissingMods => Mods.Any(mod =>
        mod.State is BagModState.Missing or BagModState.Removed or BagModState.Updated);

    public void Update(Bag bag)
    {
        Model = bag;
        Id = bag.Id;
        Name = bag.Name;
        IsActive = bag.IsActive;
        IsOutOfSync = bag.IsOutOfSync;
        Mods = bag.Mods;
        OnPropertyChanged(nameof(ActiveLabel));
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(HasMissingMods));
    }
}
