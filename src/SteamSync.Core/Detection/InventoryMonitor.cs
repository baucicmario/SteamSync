using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using SteamSync.Core.Logging;
using SteamSync.Core.Models;
using System.Runtime.InteropServices;

namespace SteamSync.Core.Detection;

public sealed class InventoryMonitor : IDisposable
{
    private readonly object _gate = new();
    private readonly List<IDisposable> _subscriptions = [];
    private readonly HashSet<string> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _timer;
    private readonly Action<string[]> _ready;
    private readonly SyncLogger _log;
    private long _deadline;
    private bool _disposed;

    internal Task Started { get; }

    private static readonly (RegistryKey Root, string Path)[] EaRegistryKeys =
    [
        (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Origin Games"),
        (Registry.LocalMachine, @"SOFTWARE\Origin Games"),
        (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Electronic Arts"),
        (Registry.LocalMachine, @"SOFTWARE\Electronic Arts"),
        (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\EA Games"),
        (Registry.LocalMachine, @"SOFTWARE\EA Games")
    ];

    private static readonly (RegistryKey Root, string Path)[] BattleNetRegistryKeys =
    [
        (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Blizzard Entertainment"),
        (Registry.LocalMachine, @"SOFTWARE\Blizzard Entertainment"),
        (Registry.CurrentUser, @"Software\Blizzard Entertainment")
    ];

    private static readonly (RegistryKey Root, string Path)[] RockstarRegistryKeys =
    [
        (Registry.LocalMachine, @"SOFTWARE\Rockstar Games"),
        (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Rockstar Games"),
        (Registry.CurrentUser, @"SOFTWARE\Rockstar Games"),
        (Registry.CurrentUser, @"SOFTWARE\WOW6432Node\Rockstar Games")
    ];

    public InventoryMonitor(AppSettings settings, SyncLogger log, Action<string[]> ready,
        IReadOnlyCollection<string>? onlySources = null)
    {
        _log = log;
        _ready = ready;
        _timer = new Timer(Flush);
        var filter = onlySources == null ? null : new HashSet<string>(onlySources, StringComparer.OrdinalIgnoreCase);
        bool Wants(string source) => filter == null || filter.Contains(source);
        bool epic = settings.DetectEpic && Wants("Epic");
        bool gog = settings.DetectGog && Wants("GOG");
        bool ubisoft = settings.DetectUbisoft && Wants("Ubisoft");
        bool ea = settings.DetectEa && Wants("EA");
        bool battleNet = settings.DetectBattleNet && Wants("BattleNet");
        bool rockstar = settings.DetectRockstar && Wants("Rockstar");
        var roots = settings.CustomScanDirectories.Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(Wants).ToArray();
        Started = Task.Run(() =>
        {
            if (epic)
            {
                Watch(EpicGamesDetector.ManifestsPath, "*.item", "Epic");
                try
                {
                    foreach (var root in EpicGamesDetector.GetDefaultEglv2Paths())
                        Watch(root, "installations.jsonl", "Epic");
                }
                catch (Exception ex) { Failed(ex); }
            }
            if (gog) Subscribe(() => new RegistryWatch(Registry.LocalMachine, GogDetector.RegistryPath, () => Signal("GOG"), Failed));
            if (ubisoft)
                foreach (var path in new[] { UbisoftDetector.RegistryPath32, UbisoftDetector.RegistryPath64 })
                    Subscribe(() => new RegistryWatch(Registry.LocalMachine, path, () => Signal("Ubisoft"), Failed));
            if (ea)
            {
                static bool IsEaManifest(string path) =>
                    path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                    path.EndsWith(".mfst", StringComparison.OrdinalIgnoreCase);
                foreach (var dir in EaAppDetector.ManifestSearchPaths.Distinct(StringComparer.OrdinalIgnoreCase))
                    Watch(dir, "*", "EA", includeSubdirectories: true, accept: IsEaManifest);
                foreach (var (regRoot, path) in EaRegistryKeys)
                    Subscribe(() => new RegistryWatch(regRoot, path, () => Signal("EA"), Failed));
            }
            if (battleNet)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var dbPath in BattleNetDetector.ProductDbPaths)
                {
                    if (Path.GetDirectoryName(dbPath) is { } dir && Path.GetFileName(dbPath) is { Length: > 0 } file &&
                        seen.Add(dir + "|" + file))
                        Watch(dir, file, "BattleNet");
                }
                foreach (var (regRoot, path) in BattleNetRegistryKeys)
                    Subscribe(() => new RegistryWatch(regRoot, path, () => Signal("BattleNet"), Failed));
            }
            if (rockstar)
            {
                Watch(RockstarDetector.LocalAppDataPath, "*.xml", "Rockstar");
                foreach (var (regRoot, path) in RockstarRegistryKeys)
                    Subscribe(() => new RegistryWatch(regRoot, path, () => Signal("Rockstar"), Failed));
            }
            foreach (var root in roots)
                if (Path.IsPathFullyQualified(root)) Watch(root, "*", root);
        });
    }

    private void Failed(Exception ex) =>
        _log.LogError("Monitoring", "Notification unavailable. Periodic discovery remains active.", ex);

    private void Watch(string directory, string filter, string source,
        bool includeSubdirectories = false, Func<string, bool>? accept = null) =>
        Subscribe(() => Directory.Exists(directory)
            ? new InventoryWatch(directory, filter, () => Signal(source), Failed,
                namesOnly: filter == "*" && accept == null, includeSubdirectories, accept) : null);

    private void Subscribe(Func<IDisposable?> factory)
    {
        lock (_gate) if (_disposed) return;
        try
        {
            var subscription = factory();
            if (subscription == null) return;
            lock (_gate)
            {
                if (!_disposed) { _subscriptions.Add(subscription); return; }
            }
            subscription.Dispose();
        }
        catch (Exception ex) { Failed(ex); }
    }

    private void Signal(string source)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _pending.Add(source);
            _deadline = Environment.TickCount64 + 4000;
            _timer.Change(4000, Timeout.Infinite);
        }
    }

    public void Retry(string[] sources)
    {
        foreach (var source in sources) Signal(source);
    }

    private void Flush(object? state)
    {
        string[] batch;
        lock (_gate)
        {
            if (_disposed || _pending.Count == 0) return;
            long remaining = _deadline - Environment.TickCount64;
            if (remaining > 0)
            {
                _timer.Change(remaining, Timeout.Infinite);
                return;
            }
            batch = _pending.ToArray();
            _pending.Clear();
        }
        _ready(batch);
    }

    public static GameDetectionService CreateDetection(AppSettings settings, SyncLogger log, string[] batch)
    {
        var include = settings.IncludeUninstalledGames;
        var service = new GameDetectionService(log) { IncludeUninstalledGames = include };
        foreach (var key in batch.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (key.Equals("Epic", StringComparison.OrdinalIgnoreCase) && settings.DetectEpic) service.RegisterDetector(new EpicGamesDetector(include));
            else if (key.Equals("GOG", StringComparison.OrdinalIgnoreCase) && settings.DetectGog) service.RegisterDetector(new GogDetector(include));
            else if (key.Equals("Ubisoft", StringComparison.OrdinalIgnoreCase) && settings.DetectUbisoft) service.RegisterDetector(new UbisoftDetector(include));
            else if (key.Equals("EA", StringComparison.OrdinalIgnoreCase) && settings.DetectEa) service.RegisterDetector(new EaAppDetector(include));
            else if (key.Equals("BattleNet", StringComparison.OrdinalIgnoreCase) && settings.DetectBattleNet) service.RegisterDetector(new BattleNetDetector(include));
            else if (key.Equals("Rockstar", StringComparison.OrdinalIgnoreCase) && settings.DetectRockstar) service.RegisterDetector(new RockstarDetector(include));
            else if (Path.IsPathFullyQualified(key) && settings.CustomScanDirectories.Contains(key, StringComparer.OrdinalIgnoreCase))
                service.RegisterDetector(new CustomFolderScanner([key], log));
        }
        return service;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Dispose();
        }
        foreach (var subscription in _subscriptions) subscription.Dispose();
    }

    private sealed class RegistryWatch : IDisposable
    {
        private readonly RegistryKey? _key;
        private readonly AutoResetEvent _signal = new(false);
        private readonly RegisteredWaitHandle? _wait;
        private bool _closed;

        [DllImport("advapi32.dll")]
        private static extern int RegNotifyChangeKeyValue(SafeRegistryHandle key, bool subtree,
            uint filter, SafeWaitHandle signal, bool asynchronous);

        // Watch subkey names and value writes independently of the registering thread.
        private int Arm() => RegNotifyChangeKeyValue(_key!.Handle, true, 0x10000000 | 1 | 4,
            _signal.SafeWaitHandle, true);

        public RegistryWatch(RegistryKey root, string path, Action changed, Action<Exception> failed)
        {
            try
            {
                _key = root.OpenSubKey(path);
                if (_key == null) return;
                int status = Arm();
                if (status != 0) throw new System.ComponentModel.Win32Exception(status);
                _wait = ThreadPool.RegisterWaitForSingleObject(_signal, (_, _) =>
                {
                    lock (_signal)
                    {
                        if (_closed) return;
                        var result = Arm();
                        if (result != 0) failed(new System.ComponentModel.Win32Exception(result));
                        changed();
                    }
                }, null, Timeout.Infinite, false);
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            lock (_signal)
            {
                if (_closed) return;
                _closed = true;
                _wait?.Unregister(null);
                _key?.Dispose();
                _signal.Dispose();
            }
        }
    }
}
