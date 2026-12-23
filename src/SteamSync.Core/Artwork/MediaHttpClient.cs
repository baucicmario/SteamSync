using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace SteamSync.Core.Artwork;

/// <summary>One connection pool, with separate request budgets for each upstream service.</summary>
internal sealed class MediaHttpClient : IDisposable
{
    internal const string GridApi = "https://www.steamgriddb.com/api/v2";
    private readonly HttpClient _http;
    private readonly string _apiKey;
    private readonly Provider _grid = new(3), _store = new(2), _images = new(4);
    private readonly ConcurrentDictionary<string, Lazy<Task<byte[]>>> _inFlight = new();

    private sealed class Provider(int limit)
    {
        public readonly SemaphoreSlim Slots = new(limit);
        private long _resumeAt;
        private int _consecutiveFailures;

        public void BackOff(TimeSpan? retry)
        {
            var delay = retry ?? TimeSpan.FromMilliseconds(500);
            var resume = Environment.TickCount64 + (long)Math.Clamp(delay.TotalMilliseconds, 50, 86_400_000);
            lock (this) _resumeAt = Math.Max(_resumeAt, resume);
        }

        public void Failed()
        {
            // Avoid waiting for a full timeout for every game when a provider is offline.
            if (Interlocked.Increment(ref _consecutiveFailures) >= 3)
                BackOff(TimeSpan.FromMinutes(1));
        }

        public void Succeeded() => Interlocked.Exchange(ref _consecutiveFailures, 0);

        public async Task WaitAsync(CancellationToken ct)
        {
            while (true)
            {
                var delay = Interlocked.Read(ref _resumeAt) - Environment.TickCount64;
                if (delay <= 0) return;
                if (delay > 5000)
                    throw new HttpRequestException("Provider paused. Retry later.", null, HttpStatusCode.TooManyRequests);
                await Task.Delay((int)delay, ct);
            }
        }
    }

    public MediaHttpClient(string apiKey, HttpMessageHandler? handler)
    {
        _apiKey = apiKey.Trim();
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromSeconds(15);
        _http.MaxResponseContentBufferSize = 24 * 1024 * 1024;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("SteamSync/1.0");
    }

    public bool CanSearch => _apiKey.Length > 0;
    public int GridRequests, StoreRequests;
    public int Downloads;
    public long DownloadedBytes;

    public async Task<T> GetJsonAsync<T>(string url, CancellationToken ct) =>
        JsonSerializer.Deserialize<T>(await GetAsync(url, false, ct)) ??
        throw new InvalidDataException("Empty metadata response.");

    public Task<byte[]> DownloadAsync(string url, CancellationToken ct) => GetAsync(url, true, ct);

    // Every participant in one batch shares the same cancellation token. Never cache failed tasks.
    private async Task<byte[]> GetAsync(string url, bool image, CancellationToken ct)
    {
        var key = image ? "image:" + url : url;
        var pending = _inFlight.GetOrAdd(key, _ => new Lazy<Task<byte[]>>(() => SendAsync(url, image, ct)));
        try { return await pending.Value; }
        finally
        {
            _inFlight.TryRemove(new KeyValuePair<string, Lazy<Task<byte[]>>>(key, pending));
        }
    }

    private async Task<byte[]> SendAsync(string url, bool image, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("Invalid media URL.");

        var provider = image ? _images : url.StartsWith(GridApi + "/", StringComparison.Ordinal) ? _grid : _store;
        await provider.Slots.WaitAsync(ct);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                await provider.WaitAsync(ct);

                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                if (provider == _grid)
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

                if (provider == _grid) Interlocked.Increment(ref GridRequests);
                else if (provider == _store) Interlocked.Increment(ref StoreRequests);
                using var response = await _http.SendAsync(request, ct);
                if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                    or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout)
                {
                    var header = response.Headers.RetryAfter;
                    provider.BackOff(header?.Delta ?? (header?.Date - DateTimeOffset.UtcNow));
                    if (attempt == 0) continue;
                    provider.BackOff(TimeSpan.FromMinutes(1));
                }

                if (provider == _grid && response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    provider.BackOff(TimeSpan.FromMinutes(5));
                response.EnsureSuccessStatusCode();
                provider.Succeeded();
                var bytes = await response.Content.ReadAsByteArrayAsync(ct);
                if (image)
                {
                    Interlocked.Increment(ref Downloads);
                    Interlocked.Add(ref DownloadedBytes, bytes.Length);
                }
                return bytes;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
                                    ex is OperationCanceledException or HttpRequestException { StatusCode: null })
        {
            provider.Failed();
            throw;
        }
        finally { provider.Slots.Release(); }
    }

    public void Dispose()
    {
        _http.Dispose();
        _grid.Slots.Dispose();
        _store.Slots.Dispose();
        _images.Slots.Dispose();
    }
}
