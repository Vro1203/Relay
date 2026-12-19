using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Connect;

public sealed class ModUpdateDownloadService : IModUpdateDownloadService
{
    private readonly IReadOnlyDictionary<ConnectPlatform, IConnectDownloadAdapter> _adapters;

    public ModUpdateDownloadService(IEnumerable<IConnectPlatformAdapter> adapters)
    {
        _adapters = adapters
            .OfType<IConnectDownloadAdapter>()
            .ToDictionary(adapter => adapter.Platform);
    }

    public Task<ConnectDownloadResult> DownloadAsync(
        ModConnectSource source,
        string fileId,
        string version,
        string destinationPath,
        IProgress<ConnectDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        if (source.Status is not (ConnectSourceStatus.Confirmed or ConnectSourceStatus.Manual)
            || source.Platform == ConnectPlatform.Unknown)
        {
            return Task.FromResult(new ConnectDownloadResult
            {
                Status = ConnectPlatformOperationStatus.InsufficientEvidence,
                Diagnostic = "Pobieranie wymaga wiarygodnego, potwierdzonego lub ręcznego źródła CONNECT."
            });
        }

        if (!_adapters.TryGetValue(source.Platform, out var adapter))
        {
            return Task.FromResult(new ConnectDownloadResult
            {
                Status = ConnectPlatformOperationStatus.NotConfigured,
                Diagnostic = "Adapter pobierania tej platformy nie jest zarejestrowany."
            });
        }

        return adapter.DownloadFileAsync(
            source,
            fileId,
            version,
            destinationPath,
            progress,
            cancellationToken);
    }
}
