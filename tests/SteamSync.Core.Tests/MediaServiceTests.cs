using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SteamSync.Core.Artwork;
using SteamSync.Core.Logging;
using SteamSync.Core.Models;

namespace SteamSync.Core.Tests;

public sealed class MediaServiceTests(Xunit.Abstractions.ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("SteamSync-media-").FullName;

    private MediaService Service(HttpMessageHandler handler, string key = "test-key") =>
        new(key, Path.Combine(_root, "cache"), new SyncLogger(false), handler);

    private static DetectedGame Game(uint id = 1001) => new()
    {
        SourceId = id.ToString(), SourceTitle = "Example II", Title = "My title",
        SteamAppId = id, IsInstalled = true, Platform = "Custom"
    };

    [Fact]
    public async Task Enrichment_UsesOneValidatedSteamMapping_AndCachesBothResults()
    {
        using var provider = new Provider(url => url.AbsolutePath switch
        {
            "/api/storesearch/" => Json(new { items = new[] { new { id = 123, name = "Example II" } } }),
            "/api/appdetails" => Json(new Dictionary<int, object>
                { [123] = new { success = true, data = new { type = "game", categories = new[] { new { id = 54 } } } } }),
            "/api/v2/games/steam/123" => Json(new { success = true, data = new { id = 400, name = "Example II" } }),
            _ => throw new InvalidOperationException(url.ToString())
        });
        var game = Game();
        using (var first = Service(provider)) await first.EnrichAsync([game]);
        Assert.Equal(123u, game.OfficialSteamAppId);
        Assert.Equal(400, game.SteamGridDbId);
        Assert.True(game.AutoVR);
        Assert.True(game.IsVR);
        Assert.Equal("My title", game.Title);
        game.Title = "Renamed";
        using (var second = Service(provider)) await second.EnrichAsync([game]);
        Assert.Equal(3, provider.Calls);
    }

    [Fact]
    public async Task Enrichment_PreservesManualOverrides_AndRejectsTitleTies()
    {
        var old = Game();
        old.SourceTitle = "Need for Speed Most Wanted (2005)";
        old.ManualVR = false;
        old.LaunchArguments = "-vr";
        var newer = Game(1002);
        newer.SourceTitle = "Need for Speed Most Wanted 2012";
        newer.ManualVR = true;
        var ambiguous = Game(1003);
        ambiguous.SourceTitle = "Need for Speed Most Wanted";
        ambiguous.ManualVR = true;
        using var provider = new Provider(_ => Json(new
        {
            success = true, data = new[]
            {
                new { id = 1, name = "Need for Speed: Most Wanted", release_date = 1351555200 },
                new { id = 2, name = "Need for Speed: Most Wanted", release_date = 1132012800 }
            }
        }));
        using var service = Service(provider);
        await service.EnrichAsync([old, newer, ambiguous]);
        Assert.Equal(2, old.SteamGridDbId);
        Assert.Equal(1, newer.SteamGridDbId);
        Assert.False(old.IsVR);
        Assert.True(newer.IsVR);
        Assert.Null(ambiguous.SteamGridDbId);
        Assert.True(ambiguous.NeedsMatchReview);
        ambiguous.ManualMatchId = 21;
        await service.EnrichAsync([old, newer, ambiguous]);
        Assert.False(ambiguous.NeedsMatchReview);
        Assert.Equal(3, provider.Calls);
    }

    [Fact]
    public async Task Failure_StaysUnknown_RetriesAfterCooldown_AndValidEmptyCategoriesMeanNo()
    {
        var game = Game();
        game.OfficialSteamAppId = 15;
        game.SteamGridDbId = 42;
        int attempt = 0;
        using var provider = new Provider(_ => ++attempt == 1
            ? throw new TaskCanceledException("Synthetic request timeout")
            : Json(new Dictionary<int, object> { [15] = new { success = true, data = new { type = "game", categories = Array.Empty<int>() } } }));
        using var service = Service(provider);
        await service.EnrichAsync([game]);
        Assert.Null(game.AutoVR);
        Assert.False(game.StoreChecked);
        Assert.True(game.RetryAfterUtc > DateTime.UtcNow);
        await service.EnrichAsync([game]);
        Assert.Equal(1, provider.Calls);
        game.RetryAfterUtc = DateTime.UtcNow.AddSeconds(-1);
        await service.EnrichAsync([game]);
        Assert.False(game.AutoVR);
        Assert.True(game.StoreChecked);
        Assert.Equal(2, provider.Calls);
    }

    [Fact]
    public async Task RateLimit_RetriesOnce_AndAuthenticationFailureIsNotRetried()
    {
        var game = Game();
        game.ManualVR = true;
        int calls = 0;
        using var provider = new Provider(_ =>
        {
            if (++calls > 1) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            return limited;
        });
        using var service = Service(provider);
        await service.EnrichAsync([game]);
        Assert.Equal(2, calls);
        Assert.False(game.MatchChecked);
        Assert.Equal(1, service.Failures);
    }

    [Fact]
    public async Task Cancellation_Propagates_WithoutPersistingFalseNegatives()
    {
        var game = Game();
        using var cancellation = new CancellationTokenSource();
        using var handler = new Provider(_ =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        });
        using var service = Service(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.EnrichAsync([game], cancellation.Token));
        Assert.False(game.StoreChecked);
        Assert.Null(game.AutoVR);
        Assert.Null(game.RetryAfterUtc);
    }

    [Fact]
    public async Task LocalFlags_AreTokenized_AndDoNotInferVrFromAnArbitrarySubstring()
    {
        using var provider = new Provider(_ => Json(new { items = Array.Empty<int>() }));
        var flagged = Game();
        flagged.LaunchArguments = "-vrmode openvr";
        var incidental = Game(1002);
        incidental.LaunchArguments = "provider://avro";
        using var service = Service(provider, "");
        await service.EnrichAsync([flagged, incidental]);
        Assert.True(flagged.AutoVR);
        Assert.Null(incidental.AutoVR);
        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task Artwork_ColdWarmRepair_CustomEdits_AndLifecycle_AcrossTwoProfiles()
    {
        string[] grids = [Path.Combine(_root, "a"), Path.Combine(_root, "b")];
        var game = Game();
        game.SteamGridDbId = 42;
        var png = Poster();
        using var provider = ArtworkProvider(png);
        using (var cold = Service(provider))
        {
            await cold.SyncArtworkAsync([game], grids);
            Assert.Equal(5, cold.Downloads);
            Assert.Equal(10, cold.GridWrites);
            Assert.Equal(0, cold.Failures);
            Assert.True(game.ArtworkCached);
        }

        string a = Path.Combine(grids[0], "1001p.png");
        string b = Path.Combine(grids[1], "1001p.png");
        byte[] color = File.ReadAllBytes(a);
        using (var warm = Service(provider))
        {
            await warm.SyncArtworkAsync([game], grids);
            Assert.Equal(0, warm.GridWrites);
            Assert.Equal(0, warm.CacheWrites);
            Assert.Equal(0, warm.VariantsGenerated);
        }

        File.Delete(b);
        MediaService.RefreshArtworkStatus([game], grids);
        Assert.False(game.ArtworkCached);
        using (var repair = Service(provider, ""))
        {
            await repair.SyncArtworkAsync([game], grids);
            Assert.Equal(1, repair.GridWrites);
            Assert.Equal(color, File.ReadAllBytes(b));
            Assert.True(game.ArtworkCached);
        }

        File.WriteAllText(a, "custom art");
        game.IsInstalled = false;
        using var lifecycle = Service(provider);
        await lifecycle.SyncArtworkAsync([game], grids);
        Assert.Equal("custom art", File.ReadAllText(a));
        byte[] gray = File.ReadAllBytes(b);
        using (var decoded = Image.Load<Rgba32>(gray))
            Assert.Equal(decoded[0, 0].R, decoded[0, 0].B);
        Assert.NotEqual(color, gray);
        Assert.Equal(5, lifecycle.VariantsGenerated);
        game.IsInstalling = true;
        await lifecycle.SyncArtworkAsync([game], grids);
        Assert.NotEqual(gray, File.ReadAllBytes(b));
        game.IsInstalled = true;
        game.IsInstalling = false;
        await lifecycle.SyncArtworkAsync([game], grids);
        Assert.Equal(color, File.ReadAllBytes(b));
        Assert.Equal("custom art", File.ReadAllText(a));
        Assert.Equal(10, provider.Calls);
    }

    [Fact]
    public async Task Artwork_SharedIdentity_OneDownloadPerAsset_AndManualOverrideUsesNewOriginals()
    {
        var game = Game();
        var copy = Game(1002);
        game.SteamGridDbId = copy.SteamGridDbId = 42;
        string grid = Path.Combine(_root, "grid");
        Directory.CreateDirectory(grid);
        var alternate = Path.Combine(grid, "1001p.jpg");
        File.WriteAllText(alternate, "existing");
        using var handler = ArtworkProvider(Poster());
        using var service = Service(handler);
        await service.SyncArtworkAsync([game, copy], [grid]);
        Assert.Equal(5, service.Downloads);
        Assert.Equal(9, service.GridWrites);
        Assert.False(File.Exists(Path.Combine(grid, "1001p.png")));
        game.ManualMatchId = 84;
        await service.SyncArtworkAsync([game, copy], [grid]);
        Assert.Equal(9, service.Downloads);
        Assert.Equal("existing", File.ReadAllText(alternate));
        Assert.Equal(42, copy.SteamGridDbId);
    }

    [Fact]
    public async Task BadImage_LeavesTheExistingGridIntact_AndDoesNotTriggerRepeatRequests()
    {
        using var provider = ArtworkProvider([0xff, 0x00, 0x55]);
        var game = Game();
        game.SteamGridDbId = 42;
        string grid = Path.Combine(_root, "grid");
        using (var service = Service(provider))
        {
            await service.SyncArtworkAsync([game], [grid]);
            Assert.Equal(5, service.Failures);
            Assert.Equal(0, service.GridWrites);
        }
        using (var next = Service(provider)) await next.SyncArtworkAsync([game], [grid]);
        Assert.Equal(10, provider.Calls);
        Assert.False(game.ArtworkCached);
    }

    [Fact]
    public async Task EmptyPrimary_UsesTheExistingStoreIdentity_AndRemembersMissingIcon()
    {
        var png = Poster();
        using var provider = new Provider(url => url.Host switch
        {
            "www.steamgriddb.com" => Json(new { success = true, data = Array.Empty<int>() }),
            "cdn.akamai.steamstatic.com" when url.AbsolutePath.StartsWith("/steam/apps/79/") =>
                new HttpResponseMessage { Content = new ByteArrayContent(png) },
            _ => throw new InvalidOperationException("Fallback performed an unexpected Store lookup.")
        });
        var game = Game();
        game.OfficialSteamAppId = 79;
        game.SteamGridDbId = 42;
        var grid = Path.Combine(_root, "grid");
        using (var cold = Service(provider))
        {
            await cold.SyncArtworkAsync([game], [grid]);
            Assert.Equal(4, cold.Downloads);
            Assert.False(game.ArtworkCached);
        }
        using var warm = Service(provider);
        await warm.SyncArtworkAsync([game], [grid]);
        Assert.Equal(0, warm.CacheWrites);
        Assert.Equal(9, provider.Calls);
    }

    [Fact]
    public async Task DamagedIndex_ConservativelyProtectsExistingFiles()
    {
        var game = Game();
        game.SteamGridDbId = 42;
        var grid = Path.Combine(_root, "grid");
        using var provider = ArtworkProvider(Poster());
        using (var initial = Service(provider)) await initial.SyncArtworkAsync([game], [grid]);
        File.WriteAllText(Path.Combine(_root, "cache", "media-index.json"), "{bad");
        var path = Path.Combine(grid, "1001p.png");
        File.WriteAllText(path, "custom");
        game.IsInstalled = false;
        using var next = Service(provider);
        await next.SyncArtworkAsync([game], [grid]);
        Assert.Equal("custom", File.ReadAllText(path));
        Assert.Equal(0, next.GridWrites);
        Assert.Equal(0, next.Downloads);
        Assert.Equal(1, next.Failures);
    }

    [Fact]
    public async Task LargeRetryAfter_DoesNotWaitForMinutesOrHammerTheProvider()
    {
        using var provider = new Provider(_ =>
        {
            var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(2));
            return limited;
        });
        var games = Enumerable.Range(1, 100).Select(i => Game((uint)i)).ToArray();
        foreach (var game in games) game.ManualVR = true;
        using var service = Service(provider);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await service.EnrichAsync(games, timeout.Token);
        Assert.InRange(provider.Calls, 1, 3);
        Assert.All(games, game => Assert.NotNull(game.RetryAfterUtc));
    }

    [Fact]
    public async Task OversizedCandidate_IsSkippedForNextValidImage()
    {
        var png = Poster();
        using var provider = new Provider(url =>
        {
            if (url.Host == "cdn.example")
                return url.AbsolutePath switch
                {
                    "/small.png" => new HttpResponseMessage { Content = new ByteArrayContent(png) },
                    "/missing.png" => new HttpResponseMessage(HttpStatusCode.NotFound),
                    _ => throw new InvalidOperationException("Oversized candidate should not be downloaded.")
                };
            return Json(new
            {
                success = true,
                data = new[]
                {
                    new { score = 10, width = 5000, height = 4000, url = "https://cdn.example/huge.png" },
                    new { score = 8, width = 600, height = 900, url = "https://cdn.example/missing.png" },
                    new { score = 5, width = 600, height = 900, url = "https://cdn.example/small.png" }
                }
            });
        });
        var game = Game();
        game.SteamGridDbId = 42;
        var grid = Path.Combine(_root, "grid");
        using var service = Service(provider);
        await service.SyncArtworkAsync([game], [grid]);
        Assert.Equal(0, service.Failures);
        Assert.Equal(5, service.GridWrites);
        Assert.True(game.ArtworkCached);
    }

    [Fact]
    public async Task ApostrophesAndTrailingVrSuffix_MatchCleanly_WithoutBreakingTies()
    {
        var behemoth = Game(2001);
        behemoth.SourceTitle = "Skydances BEHEMOTH";
        behemoth.ManualVR = true;
        var boneworks = Game(2002);
        boneworks.SourceTitle = "BONEWORKS VR";
        boneworks.ManualVR = true;
        var titanic = Game(2003);
        titanic.SourceTitle = "Titanic VR";
        titanic.ManualVR = true;
        using var provider = new Provider(url =>
        {
            var path = Uri.UnescapeDataString(url.AbsolutePath);
            if (path.EndsWith("/Skydances BEHEMOTH"))
                return Json(new { success = true, data = new[] { new { id = 11, name = "Skydance's BEHEMOTH" } } });
            if (path.EndsWith("/BONEWORKS VR"))
                return Json(new { success = true, data = Array.Empty<object>() });
            if (path.EndsWith("/BONEWORKS"))
                return Json(new { success = true, data = new[] { new { id = 12, name = "BONEWORKS" } } });
            if (path.EndsWith("/Titanic VR"))
                return Json(new { success = true, data = new[] { new { id = 13, name = "Titanic VR" } } });
            throw new InvalidOperationException(url.ToString());
        });
        using var service = Service(provider);
        await service.EnrichAsync([behemoth, boneworks, titanic]);
        Assert.Equal(11, behemoth.SteamGridDbId);
        Assert.Equal(12, boneworks.SteamGridDbId);
        Assert.Equal(13, titanic.SteamGridDbId);
        Assert.False(behemoth.NeedsMatchReview);
        Assert.False(boneworks.NeedsMatchReview);
        Assert.False(titanic.NeedsMatchReview);
    }

    [Fact]
    public async Task GridFallbackPreservesInstallmentYearAndAmbiguity()
    {
        var moss = Game();
        moss.SourceTitle = "Moss Book 2 VR";
        var old = Game(1002);
        old.SourceTitle = "Example (2005)";
        var tie = Game(1003);
        tie.SourceTitle = "Story Part 2";
        moss.ManualVR = old.ManualVR = tie.ManualVR = true;
        using var provider = new Provider(url => Uri.UnescapeDataString(url.Segments.Last()) switch
        {
            "Moss Book II" => Json(new { success = true, data = new[] { new { id = 1, name = "Moss: Book II" } } }),
            "EXAMPLE" => Json(new { success = true, data = new[]
            {
                new { id = 2, name = "Example", release_date = 1351555200 },
                new { id = 3, name = "Example", release_date = 1132012800 }
            }}),
            "Story Part 2" => Json(new { success = true, data = new[]
            {
                new { id = 4, name = "Story Part II" }, new { id = 5, name = "Story Part 2" }
            }}),
            "Story Part II" => throw new InvalidOperationException("Never retry a tie."),
            _ => Json(new { success = true, data = Array.Empty<object>() })
        });
        using var service = Service(provider);
        await service.EnrichAsync([moss, old, tie]);
        Assert.Equal(1, moss.SteamGridDbId);
        Assert.Equal(3, old.SteamGridDbId);
        Assert.Null(tie.SteamGridDbId);
        Assert.True(tie.NeedsMatchReview);
    }

    [Fact]
    public async Task OfflineStoreFallbackIsAttemptedOnlyOnceAcrossAssets()
    {
        int searches = 0;
        using var provider = new Provider(url =>
        {
            if (url.Host == "www.steamgriddb.com") return Json(new { success = true, data = Array.Empty<object>() });
            searches++;
            throw new HttpRequestException("Offline");
        });
        var game = Game();
        game.SteamGridDbId = 42;
        game.ManualVR = true;
        using var service = Service(provider);
        await service.SyncArtworkAsync([game], [Path.Combine(_root, "grid")]);
        Assert.Equal(1, searches);
        Assert.False(game.StoreChecked);
        Assert.True(game.RetryAfterUtc > DateTime.UtcNow);
    }

    [Fact]
    public async Task ColdRequestsRespectSeparateProviderLimits()
    {
        using var handler = new DelayedProvider();
        using var service = Service(handler);
        var games = Enumerable.Range(1, 24).Select(i =>
        {
            var game = Game((uint)i);
            game.OfficialSteamAppId = (uint)i;
            return game;
        }).ToList();
        await service.EnrichAsync(games);
        await service.SyncArtworkAsync(games, [Path.Combine(_root, "grid")]);
        Assert.Equal(0, service.Failures);
        Assert.Equal(120, service.Downloads);
        output.WriteLine($"Peak in-flight Store={handler.HighWater[0]}, Grid={handler.HighWater[1]}, CDN={handler.HighWater[2]}");
        Assert.InRange(handler.HighWater[0], 1, 2);
        Assert.InRange(handler.HighWater[1], 1, 3);
        Assert.InRange(handler.HighWater[2], 1, 4);
    }

    private sealed class DelayedProvider : HttpMessageHandler
    {
        private readonly int[] _active = new int[3];
        public int[] HighWater { get; } = new int[3];
        private readonly byte[] _image = Poster();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            int slot = uri.Host switch { "store.steampowered.com" => 0, "www.steamgriddb.com" => 1, "cdn.example" => 2,
                _ => throw new InvalidOperationException() };
            lock (_active) HighWater[slot] = Math.Max(HighWater[slot], ++_active[slot]);
            try
            {
                await Task.Delay(5, token);
                if (slot == 2) return new HttpResponseMessage { Content = new ByteArrayContent(_image) };
                if (slot == 0) return Json(new Dictionary<string, object>
                {
                    [uri.Query.Split('=').Last()] = new { success = true, data = new { type = "game", categories = Array.Empty<int>() } }
                });
                if (uri.AbsolutePath.Contains("/games/steam/"))
                    return Json(new { success = true, data = new { id = int.Parse(uri.Segments.Last()) } });
                return Json(new { success = true, data = new[] { new { url = "https://cdn.example" + uri.PathAndQuery } } });
            }
            finally { lock (_active) _active[slot]--; }
        }
    }

    [Fact]
    public async Task FixMatchSearchKeepsEditionsAndUsesOnlyChosenThumbnail()
    {
        var requests = new List<string>();
        var png = Poster();
        using var provider = new Provider(uri =>
        {
            requests.Add(uri.AbsolutePath);
            return Uri.UnescapeDataString(uri.AbsolutePath) switch
            {
                "/api/v2/search/autocomplete/Most Wanted" => Json(new { success = true, data = new[]
                {
                    new { id = 21, name = "Most Wanted", release_date = 1351555200 },
                    new { id = 23, name = "Most Wanted", release_date = 1132012800 }
                }}),
                "/api/v2/games/id/23" => Json(new { success = true, data = new { id = 23, name = "Most Wanted" } }),
                "/api/v2/grids/game/23" => Json(new { success = true, data = new[]
                {
                    new { url = "https://cdn.example/full.png", thumb = "https://cdn.example/small.png" }
                }}),
                "/small.png" => new HttpResponseMessage { Content = new ByteArrayContent(png) },
                _ => throw new InvalidOperationException(uri.ToString())
            };
        });
        using var service = Service(provider);
        var candidates = await service.SearchMatchesAsync("Most Wanted", "Most Wanted (2005)", default);
        Assert.Equal(2, candidates.Count);
        Assert.Equal(2012, candidates[0].Year);
        Assert.Contains("Check year", candidates[0].Evidence);
        Assert.Equal(2005, candidates[1].Year);
        Assert.Contains("Year matches", candidates[1].Evidence);
        Assert.Single(requests);
        var exact = Assert.Single(await service.SearchMatchesAsync("#23", "Most Wanted", default));
        Assert.Equal(23, exact.Id);
        var preview = await service.GetCoverPreviewAsync(exact.Id, default);
        Assert.NotNull(preview);
        using var decoded = Image.Load(preview);
        Assert.True(decoded.Width > 0);
        Assert.Equal(4, requests.Count);
        Assert.Equal(0, service.GridWrites + service.CacheWrites);
        Assert.Empty(Directory.GetFiles(_root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task FixMatchPreviewUsesCachedOriginalWithoutNetwork()
    {
        var game = Game();
        game.SteamGridDbId = 42;
        using var handler = ArtworkProvider(Poster());
        using (var media = Service(handler)) await media.SyncArtworkAsync([game], [Path.Combine(_root, "grid")]);
        int requests = handler.Calls;
        using var reopened = Service(handler, "");
        Assert.NotNull(await reopened.GetCoverPreviewAsync(42, default));
        Assert.Equal(requests, handler.Calls);
    }

    [Fact]
    public async Task ClosingFixMatchCancelsAnInFlightSearchAndKeepsTheSavedChoice()
    {
        using var provider = new PendingSearch();
        var game = Game();
        game.SetGridMatch(123);
        var vm = new SteamSync.UI.ViewModels.FixMatchViewModel(game, Service(provider));
        var request = vm.SearchCommand.ExecuteAsync(null);
        await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await vm.DisposeAsync();
        await request;
        Assert.False(vm.CanApply);
        Assert.Equal(123, game.ManualMatchId);
        Assert.Empty(vm.Candidates);
    }

    private sealed class PendingSearch : HttpMessageHandler
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        }
    }

    private static byte[] Poster()
    {
        using var image = new Image<Rgba32>(24, 24, new Rgba32(220, 40, 90));
        using var output = new MemoryStream();
        image.SaveAsPng(output);
        return output.ToArray();
    }

    private static Provider ArtworkProvider(byte[] png) => new(url =>
    {
        if (url.Host == "cdn.example") return new HttpResponseMessage { Content = new ByteArrayContent(png) };
        if (url.Host != "www.steamgriddb.com") throw new InvalidOperationException("Unexpected fallback");
        return Json(new { success = true, data = new[] { new { url = "https://cdn.example/" + url.PathAndQuery } } });
    });

    private static HttpResponseMessage Json(object payload) =>
        new() { Content = new StringContent(JsonSerializer.Serialize(payload)) };

    private sealed class Provider(Func<Uri, HttpResponseMessage> response) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            var uri = request.RequestUri!;
            if (uri.Host == "www.steamgriddb.com") Assert.Equal("test-key", request.Headers.Authorization?.Parameter);
            else Assert.Null(request.Headers.Authorization);
            return Task.FromResult(response(uri));
        }
    }

    public void Dispose() => Directory.Delete(_root, true);
}
