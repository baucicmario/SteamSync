using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using SteamSync.Core.Updates;
using Xunit;

namespace SteamSync.Core.Tests;

public sealed class AppUpdaterTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request, cancellationToken));
        }
    }

    private static string ReleaseJson(
        string tag = "v1.2.0",
        bool draft = false,
        bool prerelease = false,
        string installerUrl = "https://github.com/baucicmario/SteamSync/releases/download/v1.2.0/SteamSync-Setup.exe",
        string checksumsUrl = "https://github.com/baucicmario/SteamSync/releases/download/v1.2.0/SHA256SUMS.txt",
        bool includeChecksums = true,
        string body = "Bug fixes\r\nand improvements",
        string htmlUrl = "https://github.com/baucicmario/SteamSync/releases/tag/v1.2.0",
        long size = 1024)
    {
        var checksumAsset = includeChecksums
            ? $$""",{"name":"SHA256SUMS.txt","browser_download_url":"{{checksumsUrl}}","size":90}"""
            : "";
        return $$"""
        {
          "tag_name": "{{tag}}",
          "draft": {{(draft ? "true" : "false")}},
          "prerelease": {{(prerelease ? "true" : "false")}},
          "html_url": "{{htmlUrl}}",
          "body": "{{body.Replace("\r", "\\r").Replace("\n", "\\n")}}",
          "assets": [
            {"name":"SteamSync-Setup.exe","browser_download_url":"{{installerUrl}}","size":{{size}}}{{checksumAsset}}
          ]
        }
        """;
    }

    [Theory]
    [InlineData("v1.2.3", true, "1.2.3")]
    [InlineData("V2.0", true, "2.0.0")]
    [InlineData("1.0.0.4", true, "1.0.0.4")]
    [InlineData("1.3.0+abc123", true, "1.3.0")]
    [InlineData("v1.3.0-beta.1", false, "")]
    [InlineData("release-next", false, "")]
    [InlineData("", false, "")]
    public void TryParseReleaseVersion_HandlesStableAndInvalidTags(string tag, bool expectedOk, string expectedText)
    {
        var ok = AppUpdater.TryParseReleaseVersion(tag, out var version);
        Assert.Equal(expectedOk, ok);
        if (expectedOk)
            Assert.Equal(expectedText, AppUpdater.FormatVersion(version));
    }

    [Theory]
    [InlineData("https://api.github.com/repos/baucicmario/SteamSync/releases/latest", true)]
    [InlineData("https://github.com/baucicmario/SteamSync/releases/download/v1.0.0/SteamSync-Setup.exe", true)]
    [InlineData("https://objects.githubusercontent.com/file", true)]
    [InlineData("https://release-assets.githubusercontent.com/file", true)]
    [InlineData("http://github.com/baucicmario/SteamSync/releases", false)]
    [InlineData("https://github.com.evil.example/file", false)]
    [InlineData("https://user:pass@github.com/file", false)]
    [InlineData("https://github.com:8443/file", false)]
    public void IsAllowedGitHubUri_EnforcesHttpsAndExactHosts(string url, bool expected)
    {
        Assert.Equal(expected, AppUpdater.IsAllowedGitHubUri(url, out _));
    }

    [Fact]
    public async Task CheckForUpdateAsync_ReturnsNewerStableReleaseAndIgnoresCurrentOrPrerelease()
    {
        var json = ReleaseJson(tag: "v1.2.0");
        using var handler = new StubHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        using var updater = new AppUpdater(new Version(1, 0, 0), handler: handler);

        var result = await updater.CheckForUpdateAsync();
        Assert.True(result.Succeeded);
        Assert.NotNull(result.Update);
        Assert.Equal("1.2.0", AppUpdater.FormatVersion(result.Update!.Version));
        Assert.Equal("Bug fixes and improvements", result.Update.Summary);
        Assert.Equal("https://github.com/baucicmario/SteamSync/releases/tag/v1.2.0", result.Update.ReleaseUrl);

        using var sameUpdater = new AppUpdater(new Version(1, 2, 0), handler: handler);
        var sameResult = await sameUpdater.CheckForUpdateAsync();
        Assert.True(sameResult.Succeeded);
        Assert.Null(sameResult.Update);

        using var preHandler = new StubHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ReleaseJson(prerelease: true)) });
        using var preUpdater = new AppUpdater(new Version(1, 0, 0), handler: preHandler);
        var preResult = await preUpdater.CheckForUpdateAsync();
        Assert.True(preResult.Succeeded);
        Assert.Null(preResult.Update);
    }

    [Fact]
    public async Task CheckForUpdateAsync_HandlesNotFoundRateLimitMissingChecksumsAndHostBlock()
    {
        using var notFound = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound));
        using (var updater = new AppUpdater(new Version(1, 0, 0), handler: notFound))
        {
            var res = await updater.CheckForUpdateAsync();
            Assert.True(res.Succeeded);
            Assert.Null(res.Update);
        }

        using var rateLimit = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Forbidden));
        using (var updater = new AppUpdater(new Version(1, 0, 0), handler: rateLimit))
        {
            var res = await updater.CheckForUpdateAsync();
            Assert.False(res.Succeeded);
            Assert.Contains("rate limit", res.Error, StringComparison.OrdinalIgnoreCase);
        }

        using var missingHash = new StubHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ReleaseJson(includeChecksums: false)) });
        using (var updater = new AppUpdater(new Version(1, 0, 0), handler: missingHash))
        {
            var res = await updater.CheckForUpdateAsync();
            Assert.False(res.Succeeded);
            Assert.Contains("SHA256SUMS.txt", res.Error);
        }

        using var badHost = new StubHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ReleaseJson(installerUrl: "https://evil.example/SteamSync-Setup.exe"))
            });
        using (var updater = new AppUpdater(new Version(1, 0, 0), handler: badHost))
        {
            var res = await updater.CheckForUpdateAsync();
            Assert.False(res.Succeeded);
            Assert.Contains("allowed GitHub domain", res.Error);
        }
    }

    [Fact]
    public void ParseExpectedSha256_SupportsFormatsAndRejectsConflicts()
    {
        var hash = new string('a', 64);
        var other = new string('b', 64);
        Assert.Equal(hash.ToUpperInvariant(), AppUpdater.ParseExpectedSha256($"{hash}  SteamSync-Setup.exe\n"));
        Assert.Equal(hash.ToUpperInvariant(), AppUpdater.ParseExpectedSha256($"{hash} *./installer/output/SteamSync-Setup.exe\r\n"));
        Assert.Throws<InvalidDataException>(() => AppUpdater.ParseExpectedSha256($"{hash}  Other.exe\n"));
        Assert.Throws<InvalidDataException>(() =>
            AppUpdater.ParseExpectedSha256($"{hash}  SteamSync-Setup.exe\n{other}  SteamSync-Setup.exe\n"));
    }

    [Fact]
    public async Task DownloadAndVerifyAsync_FollowsRedirectVerifiesSha256AndCleansOldFiles()
    {
        var tempDir = Directory.CreateTempSubdirectory("SteamSync-updater-");
        try
        {
            var staleFile = Path.Combine(tempDir.FullName, "SteamSync-Setup-1.0.0.exe");
            File.WriteAllText(staleFile, "old");

            byte[] payload = [(byte)'M', (byte)'Z', 0x90, 0x00, 0x03, 0x00, 0x00, 0x00];
            var expectedHash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            var update = new UpdateInfo(
                new Version(1, 2, 0),
                "v1.2.0",
                "https://github.com/baucicmario/SteamSync/releases/tag/v1.2.0",
                "Fixes",
                "https://github.com/baucicmario/SteamSync/releases/download/v1.2.0/SteamSync-Setup.exe",
                "https://github.com/baucicmario/SteamSync/releases/download/v1.2.0/SHA256SUMS.txt",
                payload.Length);

            using var handler = new StubHandler((req, _) =>
            {
                var uri = req.RequestUri!.AbsoluteUri;
                if (uri.EndsWith("SHA256SUMS.txt", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($"{expectedHash}  SteamSync-Setup.exe\n")
                    };
                if (uri.StartsWith("https://github.com/", StringComparison.Ordinal))
                {
                    var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                    redirect.Headers.Location = new Uri("https://release-assets.githubusercontent.com/steamsync/setup.exe");
                    return redirect;
                }
                Assert.False(req.Headers.Contains("X-GitHub-Api-Version"));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(payload)
                };
            });

            using var updater = new AppUpdater(new Version(1, 0, 0), downloadDirectory: tempDir.FullName, handler: handler);
            double lastProgress = 0;
            var path = await updater.DownloadAndVerifyAsync(update, new Progress<double>(v => lastProgress = v));

            Assert.Equal(Path.Combine(tempDir.FullName, "SteamSync-Setup-1.2.0.exe"), path);
            Assert.Equal(payload, File.ReadAllBytes(path));
            Assert.False(File.Exists(staleFile));
            Assert.Empty(Directory.GetFiles(tempDir.FullName, "*.part"));
            Assert.Equal(1.0, lastProgress);
        }
        finally
        {
            tempDir.Delete(true);
        }
    }

    [Fact]
    public async Task DownloadAndVerifyAsync_RejectsHashMismatchNonPeAndBadRedirect()
    {
        var tempDir = Directory.CreateTempSubdirectory("SteamSync-updater-err-");
        try
        {
            byte[] pePayload = [(byte)'M', (byte)'Z', 0x01, 0x02];
            byte[] textPayload = Encoding.UTF8.GetBytes("not an exe");
            var update = new UpdateInfo(
                new Version(1, 2, 0),
                "v1.2.0",
                AppUpdater.ReleasesPageUrl,
                "",
                "https://github.com/baucicmario/SteamSync/releases/download/v1.2.0/SteamSync-Setup.exe",
                "https://github.com/baucicmario/SteamSync/releases/download/v1.2.0/SHA256SUMS.txt",
                pePayload.Length);

            using (var mismatch = new StubHandler((req, _) => req.RequestUri!.AbsoluteUri.EndsWith("SHA256SUMS.txt")
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{new string('0', 64)}  SteamSync-Setup.exe") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(pePayload) }))
            using (var updater = new AppUpdater(new Version(1, 0, 0), downloadDirectory: tempDir.FullName, handler: mismatch))
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => updater.DownloadAndVerifyAsync(update));
                Assert.Empty(Directory.GetFiles(tempDir.FullName));
            }

            var textHash = Convert.ToHexString(SHA256.HashData(textPayload)).ToLowerInvariant();
            using (var nonPe = new StubHandler((req, _) => req.RequestUri!.AbsoluteUri.EndsWith("SHA256SUMS.txt")
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{textHash}  SteamSync-Setup.exe") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(textPayload) }))
            using (var updater = new AppUpdater(new Version(1, 0, 0), downloadDirectory: tempDir.FullName, handler: nonPe))
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => updater.DownloadAndVerifyAsync(update));
                Assert.Empty(Directory.GetFiles(tempDir.FullName));
            }

            using (var badRedirect = new StubHandler((req, _) =>
            {
                if (req.RequestUri!.AbsoluteUri.EndsWith("SHA256SUMS.txt"))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{textHash}  SteamSync-Setup.exe") };
                var resp = new HttpResponseMessage(HttpStatusCode.Found);
                resp.Headers.Location = new Uri("https://evil.example/payload.exe");
                return resp;
            }))
            using (var updater = new AppUpdater(new Version(1, 0, 0), downloadDirectory: tempDir.FullName, handler: badRedirect))
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => updater.DownloadAndVerifyAsync(update));
                Assert.Empty(Directory.GetFiles(tempDir.FullName));
            }
        }
        finally
        {
            tempDir.Delete(true);
        }
    }

    [Fact]
    public void LaunchInstaller_UsesExpectedSilentRelaunchArguments()
    {
        var tempDir = Directory.CreateTempSubdirectory("SteamSync-launch-");
        try
        {
            var fakeExe = Path.Combine(tempDir.FullName, "SteamSync-Setup-1.2.0.exe");
            File.WriteAllBytes(fakeExe, [(byte)'M', (byte)'Z']);

            ProcessStartInfo? captured = null;
            using var updater = new AppUpdater(
                new Version(1, 0, 0),
                downloadDirectory: tempDir.FullName,
                startProcess: psi =>
                {
                    captured = psi;
                    return true;
                });

            updater.LaunchInstaller(fakeExe);

            Assert.NotNull(captured);
            Assert.Equal(fakeExe, captured!.FileName);
            Assert.Equal(tempDir.FullName, captured.WorkingDirectory);
            Assert.False(captured.UseShellExecute);
            Assert.Equal(
                ["/SILENT", "/NORESTART", "/CLOSEAPPLICATIONS", "/LAUNCHAFTERUPDATE=1"],
                captured.ArgumentList);

            Assert.Throws<FileNotFoundException>(() => updater.LaunchInstaller(Path.Combine(tempDir.FullName, "missing.exe")));
        }
        finally
        {
            tempDir.Delete(true);
        }
    }
}
