# Incremental workflow measurements

## Issue #16 — poster lifecycle

[ArtworkPosterBenchmark](../tests/SteamSync.Core.Tests/MediaServiceTests.cs) uses 100 distinct provider IDs, one temporary profile and one deterministic, noisy 600×900 PNG per title. Four other slots contain user art. Each phase opens a fresh service over the same files. The fake HTTP provider adds no latency. The cold pass transferred 107,558,400 bytes in 100 downloads and issued 100 Grid requests in both builds. Subsequent phases made zero requests.

| Phase | Before (ms) | After (ms) | Variants generated | Grid writes |
|---|---:|---:|---:|---:|
| Download installed posters | 1,220 | 1,126 | 0 | 100 |
| Generate grayscale | 10,989 | 3,107 | 100 | 100 |
| Generate striped | 9,025 | 2,146 | 100 | 100 |
| Restore cached grayscale | 453 | 505 | 0 | 100 |
| Unchanged | 9 | 7 | 0 | 0 |

These are individual Release samples on the same Windows machine. Combined generation time fell 74%. Restoring cached grayscale took 52 ms longer. Disk contention matters, with a separate run during other tests taking 6,317 ms for that restore. Live network latency, client repaint and interactive UI frame times remain unmeasured.

Ten sequential baseline operations took 46 ms for identification, 302 ms for decoding, 61 ms for grayscale and 1,981 ms for default PNG encoding. That pointed to lossless compression as the largest local cost. The encoder now uses ImageSharp's fastest compression level, which can increase file sizes. The pipeline also reuses candidate metadata and verified cache hashes. Pixel tests cover alpha, grayscale and stripe colors. Existing limits remain six game workers, two image jobs, two Store requests, three Grid requests and four CDN requests. A delayed fake provider reached 2/3/4 concurrent requests in the respective pools. Progress reports are spaced at least 250 ms apart except at completion.

Derived cache names include the original's SHA-256 and a transformation version alongside state and any launcher badge. Repairing an original under the same ID invalidates older derived output. Upgrading can regenerate older variants once. Unreferenced PNGs remain in the cache. Existing grid fingerprints still gate replacements.

To reproduce after building Release, run the following in PowerShell.

```powershell
$previous = $env:STEAMSYNC_POSTER_BENCH
try {
    $env:STEAMSYNC_POSTER_BENCH = '100'
    dotnet test tests/SteamSync.Core.Tests/SteamSync.Core.Tests.csproj -c Release --no-build --filter FullyQualifiedName~ArtworkPosterBenchmark --logger 'console;verbosity=detailed'
} finally {
    $env:STEAMSYNC_POSTER_BENCH = $previous
}
```

## Integrated check after issues #16 to #19

The 1,000-game Release fixture passed with one and two profiles. Times include discovery, enrichment, shortcut synchronization and artwork. The fixture uses tiny images and synthetic HTTP responses, so it primarily exercises file operations and incremental work.

| Profiles | Cold (ms) | Unchanged (ms) | Add one game (ms) |
|---|---:|---:|---:|
| 1 | 15,840 | 187 | 356 |
| 2 | 27,089 | 145 | 315 |

Both cold passes downloaded 5,000 assets. The two-profile run wrote 10,000 grid files. Both unchanged passes made zero provider requests, generated zero variants and wrote no cache, grid, shortcut or media rows. Adding one game downloaded five assets across either profile count. Cold time was higher than the historical sample below. There was no paired pre-change run of this tiny-image fixture in the current environment, so no end-to-end speedup is claimed.

## Reproduce the current run

Use the repository root in Windows PowerShell with the .NET 10 SDK. Build first. The isolated test uses temporary Steam profiles, databases and caches. It supplies a fake Steam process, an in-memory logger and a synthetic detector and HTTP handler. No account, key or installed game is required.

```powershell
dotnet build SteamSync.sln -c Release
$previous = $env:STEAMSYNC_BENCH_GAMES
try {
    foreach ($n in 100, 1000) {
        $env:STEAMSYNC_BENCH_GAMES = "$n"
        dotnet test tests/SteamSync.Core.Tests/SteamSync.Core.Tests.csproj -c Release --no-build --filter FullyQualifiedName~IncrementalWorkflow --logger 'console;verbosity=detailed'
    }
} finally {
    $env:STEAMSYNC_BENCH_GAMES = $previous
}
```

[WorkflowTests](../tests/SteamSync.Core.Tests/WorkflowTests.cs) runs the full sequence with one and two profiles. Each pass creates a fresh workflow and HTTP handler over the same files within one test host. The default suite uses three titles. The assertions cover work counts independently of timing.

## Method and limits

The comparison uses Release builds on the same Windows machine, synthetic installed products named `Fixture 00001` and so on, five successful 68-byte 1×1 PNG downloads per complete set, and zero simulated latency. Both runs exercise local SQLite, shortcut serialization and actual file I/O. There were zero reported failures in all measured scenarios.

The original snapshot was preserved outside the working tree. A temporary console harness replayed the old workflow with provider calls redirected to [BenchmarkFixture](../tests/SteamSync.Core.Tests/BenchmarkFixture.cs). Fixed sleeps were counted and suppressed, excluding 50,000 ms per 100 cold titles and 500,000 ms per 1,000 cold titles. The original implementation depended on machine paths and HTTP, so the baseline harness and old sources are independent of the current xUnit runner. The table records the historical sample. The command above reproduces the current side only.

These are single observations. Antivirus, JIT, test host startup and filesystem caching can change timings. Local discovery uses synthetic objects, so the figures cannot predict registry, Appx, launcher database, directory traversal, full-size image or internet latency. Times stop at workflow completion and exclude UI painting and Steam restart. Compare work counts first.

## Observed elapsed time in milliseconds

Load includes opening SQLite and reading saved rows. Old detection mixed remote VR work with discovery. Old visible includes enrichment before the first local list could be returned. New discovery is the interval from saved load to the reconciled list, before remote calls. All columns except new discovery are cumulative from the start of each pass.

| Games | Profiles | Pass | Old load | Old detect incl. VR | Old visible | Old total | New load | New discovery | New visible | New total |
|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|
| 100 | 1 | Cold | 131 | 551 | 784 | 2,230 | 50 | 63 | 113 | 1,284 |
| 100 | 1 | Warm | 2 | 41 | 81 | 86 | 11 | 22 | 33 | 69 |
| 100 | 2 | Cold | 63 | 585 | 952 | 3,162 | 14 | 17 | 31 | 648 |
| 100 | 2 | Warm | 4 | 72 | 118 | 129 | 3 | 8 | 11 | 38 |
| 1,000 | 1 | Cold | 74 | 3,223 | 5,606 | 19,272 | 41 | 100 | 141 | 5,903 |
| 1,000 | 1 | Warm | 4 | 490 | 943 | 978 | 16 | 49 | 65 | 165 |
| 1,000 | 2 | Cold | 72 | 4,018 | 7,332 | 25,872 | 21 | 63 | 84 | 6,538 |
| 1,000 | 2 | Warm | 6 | 507 | 898 | 967 | 9 | 34 | 43 | 139 |

Warm SQLite loading alone was slower in three samples. The new schema reads additional identity and preference fields. These measurements do not isolate the cause. The shorter overall runs include less remote and disk work.

## Work counts

Cells show before → after. Grid counts include API requests only. Cache writes count old VR JSON rewrites or new shared PNG and index files. Profile artwork files are separate. The new cache takes more initial writes and disk space to avoid repeat downloads and enable local state transitions.

| Games | Profiles | Pass | Store | Grid API | Downloads | Image bytes | Cache writes | VDF writes | New grid writes |
|---:|---:|---|---|---|---|---|---|---|---:|
| 100 | 1 | Cold | 200 → 200 | 700 → 600 | 500 → 500 | 34,000 → 34,000 | 100 → 501 | 1 → 1 | 500 |
| 100 | 2 | Cold | 200 → 200 | 1,200 → 600 | 1,000 → 500 | 68,000 → 34,000 | 100 → 501 | 2 → 2 | 1,000 |
| 1,000 | 1 | Cold | 2,000 → 2,000 | 7,000 → 6,000 | 5,000 → 5,000 | 340,000 → 340,000 | 1,000 → 5,001 | 1 → 1 | 5,000 |
| 1,000 | 2 | Cold | 2,000 → 2,000 | 12,000 → 6,000 | 10,000 → 5,000 | 680,000 → 340,000 | 1,000 → 5,001 | 2 → 2 | 10,000 |
| 100 | 1 / 2 | Warm | 0 → 0 | 100 → 0 | 0 → 0 | 0 → 0 | 0 → 0 | 1 / 2 → 0 | 0 |
| 1,000 | 1 / 2 | Warm | 0 → 0 | 1,000 → 0 | 0 → 0 | 0 → 0 | 0 → 0 | 1 / 2 → 0 | 0 |

All current warm passes also generated zero variants and submitted zero media rows for persistence. The discovery transaction still checks each observation against SQLite. Warm sync still reads the profile VDF and ownership journal, enumerates grid filenames, and compares desired changes. Existing files are hashed when a replacement is needed.

## Incremental and failure cases

Adding one game after each warm pass used 2 Store calls, 6 Grid API calls, 5 downloads (340 bytes), 6 cache writes and two media row saves for that game. Each selected profile received five files and one VDF rewrite. No variants were needed for these installed games.

| Games after addition | Profiles | Load ms | Visible ms | Total ms |
|---:|---:|---:|---:|---:|
| 101 | 1 | 3 | 23 | 102 |
| 101 | 2 | 3 | 20 | 134 |
| 1,001 | 1 | 14 | 106 | 286 |
| 1,001 | 2 | 9 | 74 | 413 |

- The independent `ColdRequestsRespectSeparateProviderLimits` test used 24 titles and 5 ms artificial delay per request. Observed peak outstanding requests were 2 Store, 3 Grid and 3 CDN under respective caps of 2, 3 and 4. Image work has a separate two-slot semaphore. Delay is excluded from all tables.
- `ToggleSaveRestartInstallAndRepairOnlySelectedProfiles` checks persistence after an unrelated settings save, a hidden and restored entry, a stable ID on install and repair of only the missing poster in profile B without downloads or VDF changes.
- [MediaServiceTests](../tests/SteamSync.Core.Tests/MediaServiceTests.cs) checks grayscale, installing stripes, restoration, manual artwork, cooldowns, cancellation and offline behavior. [DiscoveryRegressionTests](../tests/SteamSync.Core.Tests/DiscoveryRegressionTests.cs) checks changes to individual Epic manifests and custom directory contents using real temporary files.
- For real-world validation, time the same local library across multiple cold and warm runs with unchanged enabled sources. Compare per-detector log times and cache hits separately from enrichment. Verify client refresh and launcher prompts with disposable profiles. Never include a key, profile path or account data in shared logs.

## Follow-up from the slow custom folder report

The supplied desktop log showed one root taking 50,591 ms cold and 18 ms warm. The original log cannot separate file traversal from executable reads. The follow-up benchmark uses 100 temporary game folders, each with a copied test assembly named `play.exe` and 100 non-executable files. Each run measures discovery after fixture creation and again with the same on-disk metadata cache.

| Sample | Cold | Warm | Warm metadata hits |
|---|---:|---:|---:|
| Before custom scan changes | 10,444 ms | 34 ms | 100 |
| After early filtering and up to three metadata reads | 3,700 ms | 30 ms | 100 |

The revised cold log measured 20 ms traversal and 3,646 ms metadata. The warm log measured 16 ms and 1 ms respectively. The total includes orchestration and cache handling. The scanner now filters out irrelevant entries before creating FileInfo objects and logs individual traversal and metadata operations taking at least 250 ms. These are isolated samples. Storage, executable size and endpoint protection can affect real results. No real launcher timing or Xbox speedup was measured.

```powershell
$previous = $env:STEAMSYNC_SCAN_BENCH
try {
    $env:STEAMSYNC_SCAN_BENCH = '1'
    dotnet test tests/SteamSync.Core.Tests/SteamSync.Core.Tests.csproj -c Release --no-build --filter FullyQualifiedName~ScanPerformanceTests --logger 'console;verbosity=detailed'
} finally {
    $env:STEAMSYNC_SCAN_BENCH = $previous
}
```

After adding Fix Match the independent one- and two-profile workflow runs still met all count assertions. For 1,000 games and two profiles the sample measured 6,089 ms cold and 138 ms warm. Search and preview traffic in an explicitly opened Fix Match dialog is outside the sync benchmark.
