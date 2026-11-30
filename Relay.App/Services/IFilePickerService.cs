namespace Relay.App.Services;

public interface IFilePickerService
{
    Task<string?> PickFolderAsync(CancellationToken cancellationToken = default);
    Task<string?> PickGameExecutableAsync(CancellationToken cancellationToken = default);
    Task<string?> PickImageAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> PickFilesAsync(CancellationToken cancellationToken = default);
}
