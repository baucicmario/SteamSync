using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SteamSync.Core.Artwork;

/// <summary>One connection pool, with separate request budgets for each upstream service.</summary>
internal sealed class MediaHttpClient : IDisposable
{
    internal const string GridApi = "https://www.steamgriddb.com/api/v2";
    private readonly HttpClient _http;
    private readonly string _apiKey;
    private readonly SemaphoreSlim _grid = new(3), _store = new(2), _images = new(4);
    // Share cooldowns across operations, never requests, cancellation tokens or credentials.
    // Injected transports have their own lifetime and isolated provider state.
    private static readonly ConcurrentDictionary<string, Provider> Shared = new();
    private static readonly ConditionalWeakTable<HttpMessageHandler, ConcurrentDictionary<string, Provider>> Injected = new();
    private readonly ConcurrentDictionary<string, Provider> _providers;
    private readonly string _gridIdentity;
    private readonly ConcurrentDictionary<string, Lazy<Task<byte[]>>> _inFlight = new();

    private sealed class Provider
    {
        private long _resumeAt;
        private int _consecutiveFailures;
        private HttpStatusCode _reason;

        public void BackOff(TimeSpan? retry, HttpStatusCode reason = HttpStatusCode.TooManyRequests)
        {
            var delay = retry ?? TimeSpan.FromMilliseconds(500);
            var resume = Environment.TickCount64 + (long)Math.Clamp(delay.TotalMilliseconds, 50, 300_000);
            lock (this)
            {
                if (resume < _resumeAt) return;
                _reason = reason;
                Interlocked.Exchange(ref _resumeAt, resume);
            }
        }

        public void Failed()
        {
            // Avoid waiting for a full timeout for every game when a provider is offline.
            if (Interlocked.Increment(ref _consecutiveFailures) >= 3)
                BackOff(TimeSpan.FromMinutes(1));
        }

        public void Succeeded() => Interlocked.Exchange(ref _consecutiveFailures, 0);

        public async Task EnterAsync(SemaphoreSlim slots, CancellationToken ct)
        {
            while (true)
            {
                var delay = Interlocked.Read(ref _resumeAt) - Environment.TickCount64;
                if (delay <= 0)
                {
                    await slots.WaitAsync(ct);
                    if (Interlocked.Read(ref _resumeAt) <= Environment.TickCount64) return;
                    slots.Release();
                    continue;
                }
                if (delay > 5000)
                    throw new HttpRequestException("Provider paused. Retry later.", null, _reason);
                await Task.Delay((int)delay, ct);
            }
        }
    }

    public MediaHttpClient(string apiKey, HttpMessageHandler? handler)
    {
        _apiKey = apiKey.Trim();
        _gridIdentity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_apiKey)));
        _providers = handler == null ? Shared : Injected.GetOrCreateValue(handler);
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

        var slots = image ? _images : url.StartsWith(GridApi + "/", StringComparison.Ordinal) ? _grid : _store;
        var identity = slots == _grid ? uri.IdnHost + ":" + _gridIdentity : uri.IdnHost;
        var provider = _providers.GetOrAdd(identity, _ => new Provider());
        for (var attempt = 0; ; attempt++)
        {
            await provider.EnterAsync(slots, ct);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                if (slots == _grid)
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

                if (slots == _grid) Interlocked.Increment(ref GridRequests);
                else if (slots == _store) Interlocked.Increment(ref StoreRequests);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(_http.Timeout);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                    or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout)
                {
                    var header = response.Headers.RetryAfter;
                    provider.BackOff(header?.Delta ?? (header?.Date - DateTimeOffset.UtcNow));
                    if (attempt == 0) continue;
                    provider.BackOff(TimeSpan.FromMinutes(1));
                }

                if (slots == _grid && response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    provider.BackOff(TimeSpan.FromMinutes(5), response.StatusCode);
                response.EnsureSuccessStatusCode();
                await response.Content.LoadIntoBufferAsync(_http.MaxResponseContentBufferSize, timeout.Token);
                var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
                provider.Succeeded();
                if (image)
                {
                    Interlocked.Increment(ref Downloads);
                    Interlocked.Add(ref DownloadedBytes, bytes.Length);
                }
                return bytes;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                                        ex is OperationCanceledException or HttpRequestException { StatusCode: null })
            {
                provider.Failed();
                throw;
            }
            finally { slots.Release(); }
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _grid.Dispose();
        _store.Dispose();
        _images.Dispose();
    }
}
