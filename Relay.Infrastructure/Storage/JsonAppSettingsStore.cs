using System.Text.Json;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Storage;

public sealed class JsonAppSettingsStore(AppDataPaths paths) : IAppSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly string[] SupportedThemes = ["Dark", "Orange / Black"];
    private static readonly string[] SupportedLanguages = ["pl-PL", "en-US"];
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(paths.SettingsPath))
            {
                return new AppSettings();
            }

            await using var stream = new FileStream(
                paths.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 4096, useAsync: true);
            var settings = await JsonSerializer.DeserializeAsync<AppSettings>(
                stream, JsonOptions, cancellationToken)
                ?? throw new InvalidDataException("The settings file contains no settings object.");
            Validate(settings);
            return settings;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Validate(settings);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            paths.EnsureDirectories();
            var temporaryPath = paths.SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await using (var stream = new FileStream(
                    temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    bufferSize: 4096, useAsync: true))
                {
                    await JsonSerializer.SerializeAsync(stream, settings, JsonOptions, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                }
                File.Move(temporaryPath, paths.SettingsPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void Validate(AppSettings settings)
    {
        if (settings.Theme is null || !SupportedThemes.Contains(settings.Theme, StringComparer.Ordinal))
            throw new InvalidDataException("The settings file contains an unsupported theme value.");
        if (settings.Language is null
            || !SupportedLanguages.Contains(settings.Language, StringComparer.Ordinal))
            throw new InvalidDataException("The settings file contains an unsupported interface language.");
    }
}
