using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Relay.Core.Models;

namespace Relay.App.ViewModels;

public sealed partial class CatalogSuggestionViewModel(CatalogGame game) : ObservableObject, IDisposable
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Details))]
    private int? _releaseYear = game.ReleaseYear;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIcon))]
    private Bitmap? _icon;

    [ObservableProperty]
    private bool _isHighlighted;

    public CatalogGame Game { get; } = game;
    public string Name => Game.Name;
    public string Source => Game.Source;
    public string? TinyImageUrl => Game.TinyImageUrl;
    public bool HasIcon => Icon is not null;
    public string Details => ReleaseYear is { } year ? $"{Source} · {year}" : Source;

    public void Dispose()
    {
        Icon?.Dispose();
        Icon = null;
    }
}
