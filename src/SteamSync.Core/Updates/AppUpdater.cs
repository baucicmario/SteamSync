using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SteamSync.Core.Updates;

/// <summary>Metadata for a newer stable GitHub Release containing the SteamSync installer.</summary>
public sealed record UpdateInfo(
    Version Version,
    string TagName,
    string ReleaseUrl,
    string Summary,
    string InstallerUrl,
    string ChecksumsUrl,
    long InstallerSize);

/// <summary>Outcome of a release update check.</summary>
public sealed record UpdateCheckResult(UpdateInfo? Update, string? Error)
{
    public bool HasUpdate => Update != null;
    public bool Succeeded => Error == null;
}

/// <summary>
/// Checks public GitHub Releases for newer SteamSync installers, downloads and verifies
/// SHA-256 checksums, and launches the Inno Setup installer for in-place upgrades.
/// </summary>
public sealed class AppUpdater : IDisposable
{
    public const string DefaultRepository = "baucicmario/SteamSync";
    public const string InstallerAssetName = "SteamSync-Setup.exe";
    public const string ChecksumsAssetName = "SHA256SUMS.txt";
    public const string LatestReleaseApiUrl = $"https://api.github.com/repos/{DefaultRepository}/releases/latest";
    public const string ReleasesPageUrl = $"https://github.com/{DefaultRepository}/releases";

    private const int MaxRedirects = 5;
    private const long MaxJsonBytes = 2 * 1024 * 1024;
    private const long MaxChecksumsBytes = 64 * 1024;
    private const long MaxInstallerBytes = 250 * 1024 * 1024;
    private const int MaxSummaryLength = 320;

    private static readonly string[] AllowedHosts =
    [
        "api.github.com",
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com"
    ];

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Version _currentVersion;
    private readonly string _latestReleaseUrl;
    private readonly string _downloadDirectory;
    private readonly Func<ProcessStartInfo, bool> _startProcess;

    public Version CurrentVersion => _currentVersion;
    public string CurrentVersionText => FormatVersion(_currentVersion);

    public AppUpdater(
        Version? currentVersion = null,
        string? latestReleaseUrl = null,
        string? downloadDirectory = null,
        HttpMessageHandler? handler = null,
        Func<ProcessStartInfo, bool>? startProcess = null)
    {
        _currentVersion = NormalizeVersion(currentVersion ?? GetEntryVersion());
        _latestReleaseUrl = latestReleaseUrl ?? LatestReleaseApiUrl;
        _downloadDirectory = downloadDirectory ?? GetDefaultDownloadDirectory();
        _startProcess = startProcess ?? (psi => Process.Start(psi) != null);

        if (handler != null)
        {
            _http = new HttpClient(handler, disposeHandler: false);
            _ownsHttp = true;
        }
        else
        {
            // Handle redirects manually so every hop enforces HTTPS and GitHub host allowlisting.
            var socketHandler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            _http = new HttpClient(socketHandler, disposeHandler: true);
            _ownsHttp = true;
        }

        _http.Timeout = Timeout.InfiniteTimeSpan;
    }

    public static Version GetEntryVersion()
        => NormalizeVersion(Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(1, 0, 0, 0));

    public static string GetDefaultDownloadDirectory()
        => Path.Combine(Path.GetTempPath(), "SteamSync", "Updates");

    public static string FormatVersion(Version version)
    {
        var normalized = NormalizeVersion(version);
        return normalized.Revision > 0
            ? $"{normalized.Major}.{normalized.Minor}.{normalized.Build}.{normalized.Revision}"
            : $"{normalized.Major}.{normalized.Minor}.{normalized.Build}";
    }

    public static Version NormalizeVersion(Version version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return new Version(
            version.Major,
            Math.Max(0, version.Minor),
            Math.Max(0, version.Build),
            Math.Max(0, version.Revision));
    }

    public static bool TryParseReleaseVersion(string? tagName, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(tagName)) return false;

        var text = tagName.Trim();
        if (text.StartsWith('v') || text.StartsWith('V'))
            text = text[1..];

        var plusIndex = text.IndexOf('+');
        if (plusIndex >= 0) text = text[..plusIndex];

        // Reject prerelease suffixes (e.g. 1.2.0-beta.1) for the stable update channel.
        if (text.IndexOf('-') >= 0) return false;

        if (!Version.TryParse(text, out var parsed) || parsed == null) return false;
        version = NormalizeVersion(parsed);
        return true;
    }

    public static bool IsAllowedGitHubUri(string? url, out Uri? uri)
    {
        uri = null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var candidate)) return false;
        if (!string.Equals(candidate.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrEmpty(candidate.UserInfo)) return false;
        if (!candidate.IsDefaultPort) return false;

        var host = candidate.IdnHost;
        if (!AllowedHosts.Any(allowed => string.Equals(host, allowed, StringComparison.OrdinalIgnoreCase)))
            return false;

        uri = candidate;
        return true;
    }

    public static bool IsAllowedReleasePageUri(string? url)
        => IsAllowedGitHubUri(url, out var uri) &&
           string.Equals(uri!.IdnHost, "github.com", StringComparison.OrdinalIgnoreCase) &&
           uri.AbsolutePath.StartsWith($"/{DefaultRepository}/", StringComparison.OrdinalIgnoreCase);

    public async Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default)
    {
        try
        {
            if (!IsAllowedGitHubUri(_latestReleaseUrl, out var apiUri) || apiUri == null)
                return new UpdateCheckResult(null, "Update endpoint URL is not allowed.");

            using var response = await SendWithRedirectsAsync(
                apiUri,
                expectJson: true,
                timeout: TimeSpan.FromSeconds(15),
                ct);

            if (response.StatusCode == HttpStatusCode.NotFound)
                return new UpdateCheckResult(null, null);

            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                return new UpdateCheckResult(null, "GitHub rate limit reached. Try again later.");

            response.EnsureSuccessStatusCode();
            var bytes = await ReadBoundedBytesAsync(response.Content, MaxJsonBytes, ct);
            var update = ParseReleaseJson(bytes, _currentVersion);
            return new UpdateCheckResult(update, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidDataException or JsonException)
        {
            return new UpdateCheckResult(null, ex.Message);
        }
    }

    public static UpdateInfo? ParseReleaseJson(ReadOnlySpan<byte> json, Version currentVersion)
    {
        var current = NormalizeVersion(currentVersion);
        using var doc = JsonDocument.Parse(json.ToArray());
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Unexpected GitHub release response.");

        if (root.TryGetProperty("draft", out var draftProp) && draftProp.ValueKind == JsonValueKind.True)
            return null;
        if (root.TryGetProperty("prerelease", out var preProp) && preProp.ValueKind == JsonValueKind.True)
            return null;

        var tagName = root.TryGetProperty("tag_name", out var tagProp) && tagProp.ValueKind == JsonValueKind.String
            ? tagProp.GetString()
            : null;
        if (!TryParseReleaseVersion(tagName, out var releaseVersion))
            throw new InvalidDataException("Release tag is not a valid stable version.");

        if (releaseVersion <= current)
            return null;

        string? installerUrl = null;
        string? checksumsUrl = null;
        long installerSize = 0;

        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Release does not include downloadable assets.");

        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object) continue;
            var name = asset.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
                ? nameProp.GetString()
                : null;
            var url = asset.TryGetProperty("browser_download_url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String
                ? urlProp.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url)) continue;

            if (string.Equals(name, InstallerAssetName, StringComparison.OrdinalIgnoreCase))
            {
                installerUrl = url;
                if (asset.TryGetProperty("size", out var sizeProp) && sizeProp.TryGetInt64(out var size) && size > 0)
                    installerSize = size;
            }
            else if (string.Equals(name, ChecksumsAssetName, StringComparison.OrdinalIgnoreCase))
            {
                checksumsUrl = url;
            }
        }

        if (installerUrl == null || checksumsUrl == null)
            throw new InvalidDataException($"Release {tagName} is missing {InstallerAssetName} or {ChecksumsAssetName}.");

        if (!IsAllowedGitHubUri(installerUrl, out _) || !IsAllowedGitHubUri(checksumsUrl, out _))
            throw new InvalidDataException("Release asset URL is not hosted on an allowed GitHub domain.");

        if (installerSize > MaxInstallerBytes)
            throw new InvalidDataException("Release installer exceeds the maximum allowed size.");

        var htmlUrl = root.TryGetProperty("html_url", out var htmlProp) && htmlProp.ValueKind == JsonValueKind.String
            ? htmlProp.GetString()
            : null;
        var releaseUrl = IsAllowedReleasePageUri(htmlUrl) ? htmlUrl! : ReleasesPageUrl;

        var body = root.TryGetProperty("body", out var bodyProp) && bodyProp.ValueKind == JsonValueKind.String
            ? bodyProp.GetString()
            : null;

        return new UpdateInfo(
            releaseVersion,
            tagName!.Trim(),
            releaseUrl,
            NormalizeSummary(body),
            installerUrl,
            checksumsUrl,
            installerSize);
    }

    public static string ParseExpectedSha256(string checksumsText, string assetName = InstallerAssetName)
    {
        if (string.IsNullOrWhiteSpace(checksumsText))
            throw new InvalidDataException($"{ChecksumsAssetName} is empty.");

        string? found = null;
        foreach (var rawLine in checksumsText.Split('\n'))
        {
            var line = rawLine.Trim().TrimStart('\uFEFF');
            if (line.Length == 0 || line.StartsWith('#')) continue;

            var splitIndex = line.IndexOfAny([' ', '\t']);
            if (splitIndex != 64) continue;

            var hash = line[..64];
            if (!hash.All(Uri.IsHexDigit)) continue;

            var filePart = line[splitIndex..].TrimStart(' ', '\t');
            if (filePart.StartsWith('*')) filePart = filePart[1..];
            filePart = filePart.Trim().Replace('\\', '/');
            var fileName = Path.GetFileName(filePart);
            if (!string.Equals(fileName, assetName, StringComparison.OrdinalIgnoreCase)) continue;

            var normalized = hash.ToUpperInvariant();
            if (found != null && !string.Equals(found, normalized, StringComparison.Ordinal))
                throw new InvalidDataException($"Conflicting SHA-256 entries found for {assetName}.");
            found = normalized;
        }

        return found ?? throw new InvalidDataException($"{ChecksumsAssetName} does not contain a valid SHA-256 hash for {assetName}.");
    }

    public async Task<string> DownloadAndVerifyAsync(
        UpdateInfo update,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (!IsAllowedGitHubUri(update.InstallerUrl, out var installerUri) || installerUri == null ||
            !IsAllowedGitHubUri(update.ChecksumsUrl, out var checksumsUri) || checksumsUri == null)
            throw new InvalidDataException("Update download URL is not hosted on an allowed GitHub domain.");

        if (update.InstallerSize > MaxInstallerBytes)
            throw new InvalidDataException("Installer exceeds the maximum allowed size.");

        string expectedHex;
        using (var checksumResponse = await SendWithRedirectsAsync(checksumsUri, expectJson: false, TimeSpan.FromSeconds(20), ct))
        {
            checksumResponse.EnsureSuccessStatusCode();
            var checksumBytes = await ReadBoundedBytesAsync(checksumResponse.Content, MaxChecksumsBytes, ct);
            expectedHex = ParseExpectedSha256(Encoding.UTF8.GetString(checksumBytes), InstallerAssetName);
        }

        Directory.CreateDirectory(_downloadDirectory);
        var versionText = FormatVersion(update.Version);
        var finalPath = Path.Combine(_downloadDirectory, $"SteamSync-Setup-{versionText}.exe");
        var tempPath = Path.Combine(_downloadDirectory, $"SteamSync-Setup-{versionText}-{Guid.NewGuid():N}.part");

        try
        {
            using (var response = await SendWithRedirectsAsync(installerUri, expectJson: false, TimeSpan.FromMinutes(10), ct))
            {
                response.EnsureSuccessStatusCode();
                var totalLength = response.Content.Headers.ContentLength ?? (update.InstallerSize > 0 ? update.InstallerSize : -1);
                if (totalLength > MaxInstallerBytes)
                    throw new InvalidDataException("Installer exceeds the maximum allowed size.");

                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                await using (var destination = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 81920,
                    useAsync: true))
                {
                    var buffer = new byte[81920];
                    long received = 0;
                    int read;
                    byte first = 0, second = 0;
                    int headerBytes = 0;

                    while ((read = await source.ReadAsync(buffer, ct)) > 0)
                    {
                        if (headerBytes < 2)
                        {
                            if (headerBytes == 0)
                            {
                                first = buffer[0];
                                headerBytes = 1;
                                if (read > 1)
                                {
                                    second = buffer[1];
                                    headerBytes = 2;
                                }
                            }
                            else
                            {
                                second = buffer[0];
                                headerBytes = 2;
                            }
                        }

                        received += read;
                        if (received > MaxInstallerBytes)
                            throw new InvalidDataException("Installer exceeded the maximum allowed download size.");

                        hasher.AppendData(buffer, 0, read);
                        await destination.WriteAsync(buffer.AsMemory(0, read), ct);

                        if (totalLength > 0)
                            progress?.Report(Math.Clamp((double)received / totalLength, 0, 1));
                    }

                    if (received == 0 || headerBytes < 2 || first != (byte)'M' || second != (byte)'Z')
                        throw new InvalidDataException("Downloaded file is not a valid Windows executable.");

                    await destination.FlushAsync(ct);
                }

                var actualHash = hasher.GetHashAndReset();
                var expectedHash = Convert.FromHexString(expectedHex);
                if (!CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
                    throw new InvalidDataException("Downloaded installer failed SHA-256 verification.");
            }

            File.Move(tempPath, finalPath, overwrite: true);
            progress?.Report(1.0);
            CleanupStaleDownloads(finalPath);
            return finalPath;
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    public void LaunchInstaller(string installerPath)
    {
        if (string.IsNullOrWhiteSpace(installerPath) || !File.Exists(installerPath))
            throw new FileNotFoundException("Downloaded installer could not be found.", installerPath);

        var startInfo = new ProcessStartInfo
        {
            FileName = installerPath,
            WorkingDirectory = Path.GetDirectoryName(installerPath) ?? string.Empty,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add("/SILENT");
        startInfo.ArgumentList.Add("/NORESTART");
        startInfo.ArgumentList.Add("/CLOSEAPPLICATIONS");
        startInfo.ArgumentList.Add("/LAUNCHAFTERUPDATE=1");

        if (!_startProcess(startInfo))
            throw new InvalidOperationException("Failed to launch SteamSync installer.");
    }

    private async Task<HttpResponseMessage> SendWithRedirectsAsync(
        Uri initialUri,
        bool expectJson,
        TimeSpan timeout,
        CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        var currentUri = initialUri;
        for (int redirectCount = 0; ; redirectCount++)
        {
            if (!IsAllowedGitHubUri(currentUri.AbsoluteUri, out _))
                throw new InvalidDataException("Blocked redirect to a non-GitHub host.");

            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            request.Headers.UserAgent.ParseAdd($"SteamSync/{CurrentVersionText}");
            if (expectJson && string.Equals(currentUri.IdnHost, "api.github.com", StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            }

            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!IsRedirectStatus(response.StatusCode))
                return response;

            var location = response.Headers.Location;
            response.Dispose();

            if (location == null)
                throw new InvalidDataException("Redirect response did not include a Location header.");
            if (redirectCount >= MaxRedirects)
                throw new InvalidDataException("Too many redirects while contacting GitHub.");

            currentUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
        }
    }

    private static bool IsRedirectStatus(HttpStatusCode code)
        => code is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static async Task<byte[]> ReadBoundedBytesAsync(HttpContent content, long maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength is long length && length > maxBytes)
            throw new InvalidDataException("Response exceeded the maximum allowed size.");

        await using var stream = await content.ReadAsStreamAsync(ct);
        using var memory = new MemoryStream();
        var buffer = new byte[16384];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException("Response exceeded the maximum allowed size.");
            memory.Write(buffer, 0, read);
        }
        return memory.ToArray();
    }

    private static string NormalizeSummary(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return string.Empty;
        var collapsed = string.Join(
            " ",
            body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (collapsed.Length <= MaxSummaryLength) return collapsed;
        return collapsed[..(MaxSummaryLength - 1)].TrimEnd() + "…";
    }

    private void CleanupStaleDownloads(string keepPath)
    {
        try
        {
            var keepFull = Path.GetFullPath(keepPath);
            foreach (var file in Directory.EnumerateFiles(_downloadDirectory, "SteamSync-Setup-*"))
            {
                if (string.Equals(Path.GetFullPath(file), keepFull, StringComparison.OrdinalIgnoreCase))
                    continue;
                TryDeleteFile(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
