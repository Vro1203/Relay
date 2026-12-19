using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Connect;

public sealed class ConnectApiClient(HttpClient httpClient)
{
    private const int MaximumResponseBytes = 4 * 1024 * 1024;
    private const long MaximumDownloadBytes = 4L * 1024 * 1024 * 1024;
    private const int MaximumAttempts = 3;
    private const int MaximumRedirects = 5;
    private const string ModIoGlobalRateLimitKey = "mod.io:global";
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromMilliseconds(200),
        TimeSpan.FromMilliseconds(500)
    ];
    private static readonly AsyncLocal<RequestMeasurement?> CurrentMeasurement = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _rateLimitedUntil = new(StringComparer.Ordinal);

    public static RequestMeasurement BeginRequestMeasurement() =>
        new(CurrentMeasurement.Value, measurement => CurrentMeasurement.Value = measurement);

    public sealed class RequestMeasurement : IDisposable
    {
        private readonly RequestMeasurement? _previous;
        private readonly Action<RequestMeasurement?> _restore;
        private int _requestCount;
        private bool _disposed;

        internal RequestMeasurement(
            RequestMeasurement? previous,
            Action<RequestMeasurement?> restore)
        {
            _previous = previous;
            _restore = restore;
            CurrentMeasurement.Value = this;
        }

        public int RequestCount => Volatile.Read(ref _requestCount);

        internal void Increment() => Interlocked.Increment(ref _requestCount);

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _restore(_previous);
        }
    }

    private static void CountRequest() => CurrentMeasurement.Value?.Increment();

    public static ConnectApiClient CreateDefault() =>
        new(new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        })
        {
            Timeout = TimeSpan.FromSeconds(20)
        });

    public async Task<ConnectApiResponse> SendJsonAsync(
        Func<HttpRequestMessage> requestFactory,
        ConnectPlatform platform,
        IConnectCredentialProvider credentials,
        bool requiresApiKey = false,
        bool apiKeyInQuery = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var lease = await credentials.AcquireAsync(
            platform,
            ConnectCredentialKind.ApiKey,
            cancellationToken);
        if (requiresApiKey && lease is null)
        {
            return new ConnectApiResponse(
                ConnectPlatformOperationStatus.AuthenticationRequired,
                Diagnostic: "Brak klucza API w Windows Credential Manager.");
        }

        var apiKey = lease is null ? null : new string(lease.Secret.Span);
        for (var attempt = 0; attempt < MaximumAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var request = requestFactory();
            if (apiKey is not null)
            {
                if (apiKeyInQuery)
                {
                    var builder = new UriBuilder(request.RequestUri
                        ?? throw new InvalidOperationException("Żądanie CONNECT nie ma adresu URL."));
                    var query = builder.Query.TrimStart('?');
                    var keyParameter = "api_key=" + Uri.EscapeDataString(apiKey);
                    builder.Query = string.IsNullOrEmpty(query) ? keyParameter : query + "&" + keyParameter;
                    request.RequestUri = builder.Uri;
                }
                else
                {
                    request.Headers.TryAddWithoutValidation("apikey", apiKey);
                }
            }

            if (platform == ConnectPlatform.NexusMods)
            {
                request.Headers.TryAddWithoutValidation("Application-Name", "Relay");
                request.Headers.TryAddWithoutValidation("Application-Version", RelayApplicationInfo.Version);
            }

            var rateLimitKey = RateLimitKey(request.RequestUri);
            if (_rateLimitedUntil.TryGetValue(rateLimitKey, out var blockedUntil))
            {
                var remaining = blockedUntil - DateTimeOffset.UtcNow;
                if (remaining > TimeSpan.Zero)
                {
                    return new ConnectApiResponse(
                        ConnectPlatformOperationStatus.RateLimited,
                        RetryAfter: remaining,
                        Diagnostic: "Platforma nadal ogranicza zapytania; ponów je po upływie Retry-After.");
                }
                _rateLimitedUntil.TryRemove(rateLimitKey, out _);
            }
            if (platform == ConnectPlatform.ModIo
                && _rateLimitedUntil.TryGetValue(ModIoGlobalRateLimitKey, out var globalBlockedUntil))
            {
                var remaining = globalBlockedUntil - DateTimeOffset.UtcNow;
                if (remaining > TimeSpan.Zero)
                {
                    return new ConnectApiResponse(
                        ConnectPlatformOperationStatus.RateLimited,
                        RetryAfter: remaining,
                        Diagnostic: "mod.io nadal ogranicza zapytania globalnie; ponów je po upływie Retry-After.");
                }
                _rateLimitedUntil.TryRemove(ModIoGlobalRateLimitKey, out _);
            }

            try
            {
                CountRequest();
                using var response = await httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
                if ((int)response.StatusCode == 429)
                {
                    var retryAfter = GetRetryAfter(response.Headers.RetryAfter);
                    var blockedUntilAt = DateTimeOffset.UtcNow + retryAfter;
                    _rateLimitedUntil[rateLimitKey] = blockedUntilAt;
                    if (platform == ConnectPlatform.ModIo
                        && await IsGlobalModIoLimitAsync(response, cancellationToken))
                    {
                        _rateLimitedUntil[ModIoGlobalRateLimitKey] = blockedUntilAt;
                    }
                    return new ConnectApiResponse(
                        ConnectPlatformOperationStatus.RateLimited,
                        RetryAfter: retryAfter,
                        Diagnostic: "Platforma ograniczyła zapytania; Relay nie ponawia ich przed Retry-After.");
                }

                if (response.IsSuccessStatusCode)
                {
                    try
                    {
                        return new ConnectApiResponse(
                            ConnectPlatformOperationStatus.Succeeded,
                            await ReadBodyAsync(response, cancellationToken));
                    }
                    catch (InvalidDataException exception)
                    {
                        return new ConnectApiResponse(
                            ConnectPlatformOperationStatus.InvalidResponse,
                            Diagnostic: exception.Message);
                    }
                }

                if ((int)response.StatusCode >= 500 && attempt < MaximumAttempts - 1)
                {
                    await Task.Delay(RetryDelays[attempt], cancellationToken);
                    continue;
                }

                return new ConnectApiResponse(
                    response.StatusCode switch
                    {
                        HttpStatusCode.Unauthorized => ConnectPlatformOperationStatus.AuthenticationRequired,
                        HttpStatusCode.Forbidden => ConnectPlatformOperationStatus.AccessDenied,
                        HttpStatusCode.NotFound => ConnectPlatformOperationStatus.NotFound,
                        HttpStatusCode.BadRequest => ConnectPlatformOperationStatus.InvalidResponse,
                        _ => ConnectPlatformOperationStatus.ConnectionFailed
                    },
                    Diagnostic: $"Platforma zwróciła HTTP {(int)response.StatusCode}.");
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new ConnectApiResponse(
                    ConnectPlatformOperationStatus.TimedOut,
                    Diagnostic: "Przekroczono limit czasu zapytania CONNECT.");
            }
            catch (HttpRequestException) when (!NetworkInterface.GetIsNetworkAvailable())
            {
                return new ConnectApiResponse(
                    ConnectPlatformOperationStatus.Offline,
                    Diagnostic: "Brak połączenia sieciowego.");
            }
            catch (HttpRequestException) when (attempt < MaximumAttempts - 1)
            {
                await Task.Delay(RetryDelays[attempt], cancellationToken);
            }
            catch (HttpRequestException)
            {
                return new ConnectApiResponse(
                    ConnectPlatformOperationStatus.ConnectionFailed,
                    Diagnostic: "Nie można połączyć się z platformą.");
            }
            catch (IOException)
            {
                return new ConnectApiResponse(
                    ConnectPlatformOperationStatus.ConnectionFailed,
                    Diagnostic: "Nie udało się odczytać odpowiedzi platformy.");
            }
        }

        return new ConnectApiResponse(
            ConnectPlatformOperationStatus.ConnectionFailed,
            Diagnostic: "Nie udało się połączyć z platformą po ograniczonej liczbie prób.");
    }

    public async Task<ConnectDownloadResult> DownloadToFileAsync(
        Uri uri,
        ConnectPlatform platform,
        IConnectCredentialProvider credentials,
        string destinationPath,
        long? expectedSize = null,
        string? expectedMd5 = null,
        bool requiresApiKey = false,
        bool apiKeyInQuery = false,
        IProgress<ConnectDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        if (!IsAllowedDownloadUri(uri, platform))
            return DownloadFailure(ConnectPlatformOperationStatus.AccessDenied,
                "Adres pobierania nie wskazuje na dozwoloną domenę platformy.");
        if (expectedSize is < 0 or > MaximumDownloadBytes)
            return DownloadFailure(ConnectPlatformOperationStatus.InvalidResponse,
                "Rozmiar pliku przekracza dozwolony limit Relay.");
        if (!string.IsNullOrWhiteSpace(expectedMd5)
            && (expectedMd5.Length != 32 || !expectedMd5.All(Uri.IsHexDigit)))
        {
            return DownloadFailure(ConnectPlatformOperationStatus.InvalidResponse,
                "Platforma zwróciła nieprawidłową sumę MD5 pliku.");
        }

        using var lease = await credentials.AcquireAsync(
            platform,
            ConnectCredentialKind.ApiKey,
            cancellationToken);
        if (requiresApiKey && lease is null)
            return DownloadFailure(ConnectPlatformOperationStatus.AuthenticationRequired,
                "Brak klucza API w Windows Credential Manager.");

        var apiKey = lease is null ? null : new string(lease.Secret.Span);
        var current = uri;
        var temporaryPath = destinationPath + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            for (var redirectCount = 0; redirectCount <= MaximumRedirects; redirectCount++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsAllowedDownloadUri(current, platform))
                    return DownloadFailure(ConnectPlatformOperationStatus.AccessDenied,
                        "Przekierowanie prowadzi poza dozwolone domeny platformy.");

                using var request = CreateJsonRequest(HttpMethod.Get, current.ToString());
                request.Headers.Accept.Clear();
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
                if (platform == ConnectPlatform.NexusMods)
                {
                    request.Headers.TryAddWithoutValidation("Application-Name", "Relay");
                    request.Headers.TryAddWithoutValidation("Application-Version", RelayApplicationInfo.Version);
                }
                if (platform == ConnectPlatform.ModIo)
                    request.Headers.TryAddWithoutValidation("X-Modio-Platform", "windows");
                if (requiresApiKey
                    && apiKey is not null
                    && current.Host.Equals(uri.Host, StringComparison.OrdinalIgnoreCase))
                {
                    if (apiKeyInQuery)
                    {
                        var builder = new UriBuilder(current);
                        var query = builder.Query.TrimStart('?');
                        var keyParameter = "api_key=" + Uri.EscapeDataString(apiKey);
                        builder.Query = string.IsNullOrEmpty(query) ? keyParameter : query + "&" + keyParameter;
                        request.RequestUri = builder.Uri;
                    }
                    else
                    {
                        request.Headers.TryAddWithoutValidation("apikey", apiKey);
                    }
                }

                var rateLimitKey = RateLimitKey(current);
                if (_rateLimitedUntil.TryGetValue(rateLimitKey, out var blockedUntil))
                {
                    var remaining = blockedUntil - DateTimeOffset.UtcNow;
                    if (remaining > TimeSpan.Zero)
                    {
                        return new ConnectDownloadResult
                        {
                            Status = ConnectPlatformOperationStatus.RateLimited,
                            RetryAfter = remaining,
                            Diagnostic = "Platforma nadal ogranicza pobieranie; poczekaj przed ponowną próbą."
                        };
                    }
                    _rateLimitedUntil.TryRemove(rateLimitKey, out _);
                }
                if (platform == ConnectPlatform.ModIo
                    && _rateLimitedUntil.TryGetValue(ModIoGlobalRateLimitKey, out var globalBlockedUntil))
                {
                    var remaining = globalBlockedUntil - DateTimeOffset.UtcNow;
                    if (remaining > TimeSpan.Zero)
                    {
                        return new ConnectDownloadResult
                        {
                            Status = ConnectPlatformOperationStatus.RateLimited,
                            RetryAfter = remaining,
                            Diagnostic = "mod.io nadal ogranicza zapytania globalnie; poczekaj przed ponowną próbą."
                        };
                    }
                    _rateLimitedUntil.TryRemove(ModIoGlobalRateLimitKey, out _);
                }

                CountRequest();
                using var response = await httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
                if (IsRedirect(response.StatusCode))
                {
                    if (redirectCount == MaximumRedirects
                        || response.Headers.Location is not { } location)
                    {
                        return DownloadFailure(ConnectPlatformOperationStatus.ConnectionFailed,
                            "Platforma zwróciła zbyt wiele przekierowań pobierania.");
                    }
                    current = location.IsAbsoluteUri ? location : new Uri(current, location);
                    continue;
                }

                if ((int)response.StatusCode == 429)
                {
                    var retryAfter = GetRetryAfter(response.Headers.RetryAfter);
                    _rateLimitedUntil[RateLimitKey(current)] = DateTimeOffset.UtcNow + retryAfter;
                    if (platform == ConnectPlatform.ModIo
                        && await IsGlobalModIoLimitAsync(response, cancellationToken))
                    {
                        _rateLimitedUntil[ModIoGlobalRateLimitKey] = DateTimeOffset.UtcNow + retryAfter;
                    }
                    return new ConnectDownloadResult
                    {
                        Status = ConnectPlatformOperationStatus.RateLimited,
                        RetryAfter = retryAfter,
                        Diagnostic = "Platforma ograniczyła pobieranie; Relay nie ponawia go przed Retry-After."
                    };
                }
                if (!response.IsSuccessStatusCode)
                    return DownloadFailure(response.StatusCode switch
                    {
                        HttpStatusCode.Unauthorized => ConnectPlatformOperationStatus.AuthenticationRequired,
                        HttpStatusCode.Forbidden => ConnectPlatformOperationStatus.AccessDenied,
                        HttpStatusCode.NotFound => ConnectPlatformOperationStatus.NotFound,
                        _ => ConnectPlatformOperationStatus.ConnectionFailed
                    }, $"Platforma zwróciła HTTP {(int)response.StatusCode} podczas pobierania.");

                var totalBytes = response.Content.Headers.ContentLength ?? expectedSize;
                if (totalBytes is > MaximumDownloadBytes
                    || (expectedSize.HasValue && response.Content.Headers.ContentLength is { } contentLength
                        && contentLength != expectedSize.Value))
                {
                    return DownloadFailure(ConnectPlatformOperationStatus.InvalidResponse,
                        "Rozmiar odpowiedzi nie zgadza się z metadanymi pliku.");
                }

                var destinationDirectory = Path.GetDirectoryName(Path.GetFullPath(destinationPath))
                    ?? throw new IOException("Nie można ustalić katalogu docelowego pobierania.");
                Directory.CreateDirectory(destinationDirectory);
                if (File.Exists(destinationPath))
                    return DownloadFailure(ConnectPlatformOperationStatus.InvalidResponse,
                        "Plik docelowy już istnieje; Relay nie nadpisze go.");

                await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
                string sha256Text;
                string? md5Text;
                long bytesReceived;
                await using (var target = new FileStream(
                    temporaryPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    128 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan))
                using (var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                using (var md5 = string.IsNullOrWhiteSpace(expectedMd5)
                    ? null
                    : IncrementalHash.CreateHash(HashAlgorithmName.MD5))
                {
                    var buffer = new byte[128 * 1024];
                    bytesReceived = 0;
                    while (true)
                    {
                        int read;
                        using (var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                        {
                            readTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                            try
                            {
                                read = await source.ReadAsync(buffer.AsMemory(), readTimeout.Token);
                            }
                            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                            {
                                return DownloadFailure(ConnectPlatformOperationStatus.TimedOut,
                                    "Odpowiedź pobierania nie przesłała danych w wyznaczonym czasie.");
                            }
                        }
                        if (read == 0)
                            break;
                        bytesReceived += read;
                        if (bytesReceived > MaximumDownloadBytes
                            || (expectedSize.HasValue && bytesReceived > expectedSize.Value))
                        {
                            return DownloadFailure(ConnectPlatformOperationStatus.InvalidResponse,
                                "Pobrany plik przekracza rozmiar dozwolony przez metadane.");
                        }
                        sha256.AppendData(buffer, 0, read);
                        md5?.AppendData(buffer, 0, read);
                        await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                        progress?.Report(new ConnectDownloadProgress(bytesReceived, totalBytes));
                    }
                    await target.FlushAsync(cancellationToken);
                    sha256Text = Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant();
                    md5Text = md5 is null
                        ? null
                        : Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant();
                }
                if ((expectedSize.HasValue && bytesReceived != expectedSize.Value)
                    || (!string.IsNullOrWhiteSpace(expectedMd5)
                        && (md5Text is null
                            || !md5Text.Equals(expectedMd5, StringComparison.OrdinalIgnoreCase))))
                {
                    return DownloadFailure(ConnectPlatformOperationStatus.InvalidResponse,
                        "Pobrany plik nie odpowiada rozmiarowi lub sumie kontrolnej platformy.");
                }

                File.Move(temporaryPath, destinationPath);
                return new ConnectDownloadResult
                {
                    Status = ConnectPlatformOperationStatus.Succeeded,
                    FilePath = destinationPath,
                    Size = bytesReceived,
                    Sha256 = sha256Text
                };
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            return DownloadFailure(ConnectPlatformOperationStatus.TimedOut,
                "Przekroczono limit czasu pobierania.");
        }
        catch (HttpRequestException) when (!NetworkInterface.GetIsNetworkAvailable())
        {
            return DownloadFailure(ConnectPlatformOperationStatus.Offline, "Brak połączenia sieciowego.");
        }
        catch (HttpRequestException)
        {
            return DownloadFailure(ConnectPlatformOperationStatus.ConnectionFailed,
                "Nie można połączyć się z serwerem pobierania.");
        }
        catch (IOException)
        {
            return DownloadFailure(ConnectPlatformOperationStatus.ConnectionFailed,
                "Nie udało się zapisać pobranego pliku.");
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }

        return DownloadFailure(ConnectPlatformOperationStatus.ConnectionFailed,
            "Pobieranie nie zostało ukończone.");
    }

    public static HttpRequestMessage CreateJsonRequest(HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.UserAgent.ParseAdd($"Relay/{RelayApplicationInfo.Version}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
            request.Content = new StringContent(
                System.Text.Json.JsonSerializer.Serialize(body),
                Encoding.UTF8,
                "application/json");
        return request;
    }

    private static async Task<string> ReadBodyAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken);
            if (read == 0)
                break;
            if (buffer.Length + read > MaximumResponseBytes)
                throw new InvalidDataException("Odpowiedź CONNECT przekracza dozwolony rozmiar.");
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static TimeSpan GetRetryAfter(RetryConditionHeaderValue? header)
    {
        if (header?.Delta is { } delta)
            return delta <= TimeSpan.Zero ? TimeSpan.FromSeconds(60) : delta;
        if (header?.Date is { } date)
        {
            var until = date - DateTimeOffset.UtcNow;
            return until <= TimeSpan.Zero ? TimeSpan.FromSeconds(60) : until;
        }
        return TimeSpan.FromSeconds(60);
    }

    private static async Task<bool> IsGlobalModIoLimitAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            var body = await ReadBodyAsync(response, cancellationToken);
            using var document = System.Text.Json.JsonDocument.Parse(body);
            return ConnectJson.TryProperty(document.RootElement, "error", out var error)
                && ConnectJson.Integer(error, "error_ref") == 11008;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
        catch (InvalidDataException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static string RateLimitKey(Uri? uri) =>
        uri is null
            ? "unknown"
            : uri.GetLeftPart(UriPartial.Path);

    private static ConnectDownloadResult DownloadFailure(
        ConnectPlatformOperationStatus status,
        string diagnostic) =>
        new() { Status = status, Diagnostic = diagnostic };

    private static bool IsRedirect(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Redirect
            or HttpStatusCode.RedirectMethod
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static bool IsAllowedDownloadUri(Uri uri, ConnectPlatform platform)
    {
        if (!uri.IsAbsoluteUri
            || uri.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        var host = uri.IdnHost;
        return platform switch
        {
            ConnectPlatform.NexusMods => HasDomainSuffix(host, "nexusmods.com")
                || HasDomainSuffix(host, "nexus-cdn.com"),
            ConnectPlatform.Thunderstore => HasDomainSuffix(host, "thunderstore.io"),
            ConnectPlatform.ModIo => HasDomainSuffix(host, "mod.io")
                || HasDomainSuffix(host, "modapi.io"),
            _ => false
        };
    }

    private static bool HasDomainSuffix(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase)
        || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
}

public sealed record ConnectApiResponse(
    ConnectPlatformOperationStatus Status,
    string? Body = null,
    TimeSpan? RetryAfter = null,
    string? Diagnostic = null);
