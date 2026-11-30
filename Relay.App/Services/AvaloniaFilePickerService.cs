using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace Relay.App.Services;

public sealed class AvaloniaFilePickerService : IFilePickerService
{
    private Window? _owner;

    public void SetOwner(Window owner) => _owner = owner;

    public async Task<string?> PickFolderAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var owner = _owner ?? throw new InvalidOperationException("The file picker has no owning window.");
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            AllowMultiple = false,
            Title = "Wybierz folder gry"
        });

        return folders.FirstOrDefault()?.Path.LocalPath;
    }

    public Task<string?> PickGameExecutableAsync(CancellationToken cancellationToken = default) =>
        PickSingleFileAsync(
            "Wybierz główny plik wykonywalny gry",
            [new FilePickerFileType("Plik wykonywalny gry") { Patterns = ["*.exe"] }],
            cancellationToken);

    public Task<string?> PickImageAsync(CancellationToken cancellationToken = default) =>
        PickSingleFileAsync(
            "Wybierz ikonę gry",
            [new FilePickerFileType("Obrazy") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.ico"] }],
            cancellationToken);

    public async Task<IReadOnlyList<string>> PickFilesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var owner = _owner ?? throw new InvalidOperationException("The file picker has no owning window.");
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            AllowMultiple = true,
            Title = "Wybierz pliki moda",
            FileTypeFilter =
            [
                new FilePickerFileType("Archiwa i pliki moda")
                {
                    Patterns = ["*.zip", "*.rar", "*.7z", "*.*"]
                }
            ]
        });

        return files.Select(file => file.Path.LocalPath).ToArray();
    }

    private async Task<string?> PickSingleFileAsync(
        string title,
        IReadOnlyList<FilePickerFileType> fileTypes,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var owner = _owner ?? throw new InvalidOperationException("The file picker has no owning window.");
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            AllowMultiple = false,
            Title = title,
            FileTypeFilter = fileTypes
        });

        return files.FirstOrDefault()?.Path.LocalPath;
    }
}
