using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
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
    public async Task Enrichment_PreservesManualOverrides_AndFlagsTheFirstTiedCandidate()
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
        old.StoreChecked = newer.StoreChecked = ambiguous.StoreChecked = true;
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
        Assert.Equal(1, ambiguous.SteamGridDbId);
        Assert.Null(ambiguous.ManualMatchId);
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
        game.StoreChecked = true;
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
        Assert.Null(game.RetryAfterUtc);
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
        game.StoreChecked = true;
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
        foreach (var game in games) game.StoreChecked = true;
        using var service = Service(provider);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await service.EnrichAsync(games, timeout.Token);
        Assert.InRange(provider.Calls, 1, 3);
        int calls = provider.Calls;
        using var next = Service(provider);
        await next.EnrichAsync(games, timeout.Token);
        Assert.Equal(calls, provider.Calls);
        Assert.All(games, game => Assert.Null(game.RetryAfterUtc));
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
        behemoth.StoreChecked = boneworks.StoreChecked = titanic.StoreChecked = true;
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
        moss.StoreChecked = old.StoreChecked = tie.StoreChecked = true;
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
        Assert.Equal(4, tie.SteamGridDbId);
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
        Assert.Equal(23, Assert.Single(await service.SearchMatchesAsync("steamgriddb.com/game/23", "", default)).Id);
        var preview = await service.GetCoverPreviewAsync(exact.Id, default);
        Assert.NotNull(preview);
        using var decoded = Image.Load(preview);
        Assert.True(decoded.Width > 0);
        Assert.Equal(5, requests.Count);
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
        using (File.Open(Path.Combine(_root, "cache", "media.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Null(await reopened.GetCoverPreviewAsync(42, default));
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
        var request = vm.OpenAsync();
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

    [Theory]
    [InlineData("-openvr")]
    [InlineData("--openxr")]
    [InlineData("-oculus")]
    public async Task StoreIdentityIsIndependentOfLocalVrAndManualOverride(string flag)
    {
        var game = Game();
        game.LaunchArguments = flag;
        game.ExePath = @"C:\Games\VR\flat.exe";
        using var provider = new Provider(uri => uri.AbsolutePath switch
        {
            "/api/storesearch/" => Json(new { items = new[] { new { id = 21, name = "Example 2" } } }),
            "/api/appdetails" => Json(new Dictionary<int, object>
                { [21] = new { success = true, data = new { type = "game", categories = Array.Empty<int>() } } }),
            "/api/v2/games/steam/21" => Json(new { success = true, data = new { id = 4 } }),
            _ => throw new InvalidOperationException(uri.AbsolutePath)
        });
        using var service = Service(provider);
        await service.EnrichAsync([game]);
        Assert.True(game.IsVR);
        Assert.Equal(4, game.SteamGridDbId);
        game.LaunchArguments = "-openvrish";
        await service.EnrichAsync([game]);
        Assert.False(game.IsVR);
        Assert.Equal(3, provider.Calls);
        var manual = Game(2);
        manual.ManualVR = true;
        await service.EnrichAsync([manual]);
        Assert.True(manual.IsVR);
        Assert.Equal(21u, manual.OfficialSteamAppId);
        Assert.Equal(4, manual.SteamGridDbId);
    }

    [Fact]
    public async Task StoreTimeoutDoesNotBlockGridRetryAndDelistedIdIsTerminal()
    {
        var game = Game();
        game.OfficialSteamAppId = 21;
        int store = 0, grid = 0;
        using var provider = new Provider(uri => uri.AbsolutePath switch
        {
            "/api/appdetails" => ++store == 1 ? throw new TaskCanceledException()
                : Json(new Dictionary<int, object> { [21] = new { success = false } }),
            "/api/v2/games/steam/21" => ++grid == 1 ? throw new HttpRequestException()
                : Json(new { success = true, data = new { id = 4 } }),
            _ => throw new InvalidOperationException(uri.AbsolutePath)
        });
        using var service = Service(provider);
        await service.EnrichAsync([game]);
        await service.EnrichAsync([game]);
        Assert.Equal(4, game.SteamGridDbId);
        Assert.Equal(1, store);
        game.RetryAfterUtc = DateTime.UtcNow.AddSeconds(-1);
        await service.EnrichAsync([game]);
        await service.EnrichAsync([game]);
        Assert.True(game.StoreChecked);
        Assert.Equal(21u, game.OfficialSteamAppId);
        Assert.Null(game.RetryAfterUtc);
        Assert.Equal(2, store);
        Assert.Equal(2, service.Failures);
    }

    [Theory]
    [InlineData("Pokémon & Café 2", "Pokemon and Cafe II")]
    [InlineData("Story XI", "Story 11")]
    [InlineData("Story Chapter 12", "Story Chapter XII")]
    public async Task MatchingPreservesInstallmentsAcrossSpellings(string source, string match)
    {
        var game = Game();
        game.SourceTitle = source;
        game.StoreChecked = true;
        using var provider = new Provider(_ => Json(new { success = true, data = new[] { new { id = 11, name = match } } }));
        using var service = Service(provider);
        await service.EnrichAsync([game]);
        Assert.Equal(11, game.SteamGridDbId);
        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task FutureNumberIsNeverStrippedAsReleaseYear()
    {
        var game = Game();
        game.SourceTitle = "Example 2077";
        game.StoreChecked = true;
        using var provider = new Provider(_ => Json(new { success = true, data = Array.Empty<object>() }));
        using var service = Service(provider);
        await service.EnrichAsync([game]);
        Assert.Null(game.SteamGridDbId);
        Assert.True(game.NeedsMatchReview);
        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task CaseInsensitiveOwnershipSurvivesReloadAndIncompleteBatchesClearStatus()
    {
        var game = Game();
        game.SteamGridDbId = 42;
        var grid = Path.Combine(_root, "grid");
        using var provider = ArtworkProvider(Poster());
        using var service = Service(provider);
        await service.SyncArtworkAsync([game], [grid, grid.ToUpperInvariant() + "\\"]);
        Assert.True(game.ArtworkCached);
        Assert.Equal(5, service.GridWrites);
        game.IsInstalled = false;
        using var next = Service(provider, "");
        await next.SyncArtworkAsync([game], [grid.ToUpperInvariant()]);
        Assert.Equal(5, next.GridWrites);
        Assert.True(game.ArtworkCached);

        string blocked = Path.Combine(_root, "file");
        File.WriteAllText(blocked, "fixture");
        await next.SyncArtworkAsync([game], [grid, blocked]);
        Assert.False(game.ArtworkCached);
        game.ArtworkCached = true;
        await next.SyncArtworkAsync([game], []);
        Assert.False(game.ArtworkCached);
        game.ArtworkCached = true;
        await next.SyncArtworkAsync([game], [grid], profileIds: new Dictionary<uint, uint>());
        Assert.False(game.ArtworkCached);
        var duplicate = Game();
        game.ArtworkCached = duplicate.ArtworkCached = true;
        await next.SyncArtworkAsync([game, duplicate], [grid]);
        Assert.False(game.ArtworkCached);
        Assert.False(duplicate.ArtworkCached);
    }

    [Fact]
    public async Task InvalidSingleCandidateFallsBackButManualMatchNeverReusesSteamBytes()
    {
        var game = Game();
        game.SteamGridDbId = 42;
        game.OfficialSteamAppId = 79;
        string grid = Path.Combine(_root, "grid");
        string path = Path.Combine(grid, "1001p.png");
        byte[] fallback = Poster();
        using var provider = new Provider(uri => uri.Host switch
        {
            "www.steamgriddb.com" => Json(new { success = true, data = new[] { new { url = "https://cdn.example/bad" } } }),
            "cdn.example" => new HttpResponseMessage { Content = new ByteArrayContent([0, 1]) },
            "cdn.akamai.steamstatic.com" => new HttpResponseMessage { Content = new ByteArrayContent(fallback) },
            _ => throw new InvalidOperationException()
        });
        using (var cold = Service(provider)) await cold.SyncArtworkAsync([game], [grid]);
        Assert.Equal(fallback, File.ReadAllBytes(path));
        using (var preview = Service(provider, "")) Assert.Null(await preview.GetCoverPreviewAsync(42, default));
        game.SetGridMatch(42);
        using var empty = new Provider(_ => Json(new { success = true, data = Array.Empty<object>() }));
        using (var manual = Service(empty))
        {
            await manual.SyncArtworkAsync([game], [grid]);
            await manual.SyncArtworkAsync([game], [grid]);
            Assert.False(game.ArtworkCached);
            Assert.Equal(5, empty.Calls);
            Assert.Equal(0, manual.GridWrites);
        }
        MediaService.RetryManualArtwork(Path.Combine(_root, "cache"), 42);
        using var image = new Image<Rgba32>(20, 20, new Rgba32(12, 42, 255));
        using var png = new MemoryStream();
        image.SaveAsPng(png);
        using var corrected = ArtworkProvider(png.ToArray());
        using var retry = Service(corrected);
        await retry.SyncArtworkAsync([game], [grid]);
        Assert.True(game.ArtworkCached);
        Assert.Equal(png.ToArray(), File.ReadAllBytes(path));
        Assert.Equal(5, retry.GridWrites);
    }

    [Fact]
    public async Task CorruptOriginalIsForgottenEvenWithoutDownloads()
    {
        var game = Game();
        game.SteamGridDbId = 42;
        var cache = Path.Combine(_root, "cache");
        var manifest = Path.Combine(cache, "media-index.json");
        using var provider = ArtworkProvider(Poster());
        using (var cold = Service(provider)) await cold.SyncArtworkAsync([game], [Path.Combine(_root, "grid")]);
        var path = ArtworkIndex.Load(manifest).Originals.Keys.First();
        File.WriteAllText(path, "corrupt");
        using var offline = Service(provider, "");
        await offline.SyncArtworkAsync([game], [Path.Combine(_root, "other")]);
        Assert.False(ArtworkIndex.Load(manifest).Originals.ContainsKey(path));
        Assert.Equal(1, offline.CacheWrites);
        Assert.False(game.ArtworkCached);
    }

    [Fact]
    public void ConcurrentGridEditSurvivesFinalReplacementRace()
    {
        string path = Path.Combine(_root, "poster.png");
        byte[] before = [1], edit = [2];
        File.WriteAllBytes(path, before);
        Assert.Throws<IOException>(() => ArtworkIndex.Write(path, [3], Convert.ToHexString(SHA256.HashData(before)),
            replace: (temp, target, displaced) =>
            {
                File.WriteAllBytes(target, edit);
                File.Replace(temp, target, displaced);
            }));
        Assert.Equal(edit, File.ReadAllBytes(Assert.Single(Directory.GetFiles(_root, "*.displaced"))));
    }

    [Fact]
    public async Task DeniedKeyCannotPauseACorrectedKeyAndCdnBackoffIsHostSpecific()
    {
        using var provider = new CooldownProvider();
        using var denied = Service(provider, "denied");
        using var fixedKey = Service(provider);
        var game = Game();
        game.StoreChecked = true;
        await denied.EnrichAsync([game]);
        Assert.Null(game.RetryAfterUtc);
        Assert.False(game.MatchChecked);
        await fixedKey.EnrichAsync([game]);
        Assert.Equal(42, game.SteamGridDbId);
        using var http = new MediaHttpClient("", provider);
        await Assert.ThrowsAsync<HttpRequestException>(() => http.DownloadAsync("https://offline.example/img", default));
        Assert.Equal(new byte[] { 1 }, await http.DownloadAsync("https://other.example/img", default));
        Assert.Equal(4, provider.Calls);
    }

    private sealed class CooldownProvider : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            if (request.RequestUri!.Host == "www.steamgriddb.com")
                return Task.FromResult(request.Headers.Authorization?.Parameter == "denied"
                    ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                    : Json(new { success = true, data = new[] { new { id = 42, name = "Example II" } } }));
            if (request.RequestUri.Host == "other.example")
                return Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent([1]) });
            var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromHours(2));
            return Task.FromResult(limited);
        }
    }

    [Fact]
    public void AmbiguousLegacyOwnershipIsRejectedWithoutSelectingAnArbitraryHash()
    {
        string path = Path.Combine(_root, "index.json");
        var entry = new ArtworkIndex.Output("sgdb-42p", new string('A', 64));
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            Written = new Dictionary<string, ArtworkIndex.Output> { ["Grid"] = entry, ["GRID"] = entry with { Variant = "other" } }
        }));
        Assert.Throws<InvalidDataException>(() => ArtworkIndex.Load(path));
    }

    [Fact]
    public async Task FirstValidLooseSuggestionIsUsableForArtworkAndResetDoesNotConfirmIt()
    {
        var game = Game();
        game.SourceTitle = "Example";
        game.StoreChecked = true;
        using var provider = new Provider(_ => Json(new
        {
            success = true, data = new[]
            {
                new { id = 0, name = "Invalid" }, new { id = 4, name = " " },
                new { id = 7, name = "Example Remaster" }, new { id = 8, name = "Example Deluxe" }
            }
        }));
        using var media = Service(provider);
        await media.EnrichAsync([game]);
        await media.EnrichAsync([game]);
        Assert.Equal(1, provider.Calls);
        Assert.Equal(7, game.SteamGridDbId);
        Assert.True(game.NeedsMatchReview);
        Assert.Null(game.ManualMatchId);
        using var images = ArtworkProvider(Poster());
        using var artwork = Service(images);
        await artwork.SyncArtworkAsync([game], [Path.Combine(_root, "grid")]);
        Assert.True(game.ArtworkCached);
        Assert.True(game.NeedsMatchReview);
        game.SetGridMatch(null);
        Assert.True(game.NeedsMatchReview);
        Assert.Null(game.SteamGridDbId);
    }

    [Fact]
    public async Task OpeningFixMatchSearchesByTitleAndKeepsMissingCurrentEditionAvailable()
    {
        var game = Game();
        game.SteamGridDbId = 71;
        game.NeedsMatchReview = true;
        using var provider = new Provider(uri => Uri.UnescapeDataString(uri.AbsolutePath) switch
        {
            "/api/v2/search/autocomplete/Example II" => Json(new { success = true, data = new[] { new { id = 77, name = "Example II" } } }),
            "/api/v2/games/id/71" => Json(new { success = true, data = new { id = 71, name = "Example II Classic" } }),
            _ => throw new InvalidOperationException(uri.AbsolutePath)
        });
        await using var vm = new SteamSync.UI.ViewModels.FixMatchViewModel(game, Service(provider));
        await vm.OpenAsync();
        Assert.Equal("Example II", vm.Query);
        Assert.Equal([71, 77], vm.Candidates.Select(c => c.Id));
        Assert.Equal(71, vm.Selected?.Id);
        Assert.True(game.NeedsMatchReview);
        Assert.Null(game.ManualMatchId);
    }

    [Fact]
    public async Task MissingSavedListingDoesNotDiscardSuccessfulTitleSearchOrSwitchTheMatch()
    {
        var game = Game();
        game.SteamGridDbId = 71;
        game.NeedsMatchReview = true;
        using var provider = new Provider(uri => uri.AbsolutePath.EndsWith("/games/id/71")
            ? throw new HttpRequestException("Fixture unavailable")
            : Json(new { success = true, data = new[] { new { id = 77, name = "Example II" } } }));
        await using var vm = new SteamSync.UI.ViewModels.FixMatchViewModel(game, Service(provider));
        await vm.OpenAsync();
        Assert.Equal(71, vm.Selected?.Id);
        Assert.Contains("unavailable", vm.Selected!.Evidence);
        Assert.Contains(vm.Candidates, c => c.Id == 77);
        Assert.True(game.NeedsMatchReview);
        Assert.Null(game.ManualMatchId);
    }

    [Fact]
    public void InvalidSourceFingerprintCannotBecomePartOfACachePath()
    {
        string manifest = Path.Combine(_root, "media-index.json");
        File.WriteAllText(manifest, JsonSerializer.Serialize(new
        {
            Originals = new Dictionary<string, string> { ["poster.png"] = "../".PadRight(64, '1') }
        }));
        Assert.Throws<InvalidDataException>(() => ArtworkIndex.Load(manifest));
    }

    [Fact]
    public async Task RepairedSourceInvalidatesOnlyItsOwnDerivedArtworkAcrossProfiles()
    {
        var game = Game();
        game.SteamGridDbId = 42;
        game.IsInstalled = false;
        string first = Path.Combine(_root, "first");
        string second = Path.Combine(_root, "second");
        using var provider = ArtworkProvider(Poster());
        using var service = Service(provider);
        await service.SyncArtworkAsync([game], [first]);
        File.WriteAllText(Path.Combine(_root, "cache", "sgdb-v2-42p.png"), "broken");
        using var changed = new Image<Rgba32>(24, 24, new Rgba32(12, 42, 255, 150));
        using var stream = new MemoryStream();
        changed.SaveAsPng(stream);
        using var replacement = ArtworkProvider(stream.ToArray());
        using var repair = Service(replacement);
        game.IsInstalled = true;
        await repair.SyncArtworkAsync([game], [second]);
        Assert.Equal(1, repair.Downloads);
        game.IsInstalled = false;
        await repair.SyncArtworkAsync([game], [first]);
        Assert.Equal(1, repair.VariantsGenerated);
        Assert.Equal(6, repair.GridWrites);
        changed.Mutate(x => x.Grayscale());
        string poster = Path.Combine(first, "1001p.png");
        using var gray = Image.Load<Rgba32>(poster);
        Assert.Equal(changed[0, 0], gray[0, 0]);
        game.IsInstalling = true;
        await repair.SyncArtworkAsync([game], [first]);
        using var stripes = Image.Load<Rgba32>(poster);
        Assert.Equal(changed[0, 0], stripes[0, 0]);
        Assert.Equal(new Rgba32(25, 92, 161), stripes[0, 23]);
        Assert.Equal(new Rgba32(42, 166, 255), stripes[1, 23]);
    }

    [Fact]
    public async Task ArtworkPosterBenchmark()
    {
        int count = Environment.GetEnvironmentVariable("STEAMSYNC_POSTER_BENCH") == "100" ? 100 : 2;
        using var sample = new Image<Rgba32>(600, 900);
        var noise = new Random(42);
        sample.ProcessPixelRows(rows =>
        {
            for (int y = 0; y < rows.Height; y++)
            {
                var row = rows.GetRowSpan(y);
                for (int x = 0; x < row.Length; x++)
                    row[x] = new((byte)(x / 3 + noise.Next(25)), (byte)(y / 5 + noise.Next(32)), (byte)(x * y / 2200));
            }
        });
        using var stream = new MemoryStream();
        sample.SaveAsPng(stream);
        byte[] png = stream.ToArray();
        if (count == 100)
        {
            var watch = new System.Diagnostics.Stopwatch();
            Time("identify", () => Image.Identify(png));
            Time("decode", () => Image.Load<Rgba32>(png).Dispose());
            Time("grayscale", () => sample.Mutate(x => x.Grayscale()));
            Time("default encode", () => sample.SaveAsPng(Stream.Null));
            void Time(string name, Action action)
            {
                watch.Restart();
                for (int i = 0; i < 10; i++) action();
                output.WriteLine($"{name} x10 {watch.ElapsedMilliseconds} ms");
            }
        }

        string grid = Directory.CreateDirectory(Path.Combine(_root, "grid")).FullName;
        var games = Enumerable.Range(1, count).Select(i =>
        {
            var game = Game((uint)i);
            game.SteamGridDbId = i;
            foreach (string suffix in new[] { "", "_hero", "_icon", "_logo" })
                File.WriteAllText(Path.Combine(grid, i + suffix + ".png"), "custom");
            return game;
        }).ToArray();
        using var provider = ArtworkProvider(png);
        foreach (var phase in new[] { "color", "gray", "striped", "cached gray", "unchanged" })
        {
            foreach (var game in games)
            {
                game.IsInstalled = phase == "color";
                game.IsInstalling = phase == "striped";
            }
            using var service = Service(provider);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            await service.SyncArtworkAsync(games, [grid]);
            output.WriteLine($"{phase} {timer.ElapsedMilliseconds} ms, {service.Statistics}");
            Assert.Equal(0, service.Failures);
            Assert.Equal(phase == "color" ? count : 0, service.Downloads);
            Assert.Equal(phase is "gray" or "striped" ? count : 0, service.VariantsGenerated);
            Assert.Equal(phase == "unchanged" ? 0 : count, service.GridWrites);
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
