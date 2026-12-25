using System.Text.Json;
using SteamSync.Core.Models;
using static SteamSync.Core.Steam.SteamInjectorService;

namespace SteamSync.Core.Steam;

internal sealed partial class ShortcutProfile
{
    // Steam assigns its own ID and writes its VDF asynchronously. Keep live intents
    // separate from the committed journal until the closed-client merge verifies them.
    private sealed record LiveAdd(uint Requested, uint? Actual, Entry Target, Entry? Supplied = null);
    private sealed record LiveRemove(uint Id, string Source, string Title, Entry? Target = null);
    private sealed record LiveState(List<LiveAdd> Adds, List<LiveRemove> Removes);
    private readonly string _live = path + ".steamsync.live";
    private readonly HashSet<string> _blockedLive = new(StringComparer.OrdinalIgnoreCase);

    internal static bool IsDisappearedCustom(DetectedGame game, string platform) =>
        string.Equals(platform, "Custom", StringComparison.OrdinalIgnoreCase) &&
        !game.IsInstalled && !game.IsInstalling &&
        string.IsNullOrWhiteSpace(game.ExePath) && string.IsNullOrWhiteSpace(game.InstallExe);

    private static bool IsUninstalledShortcut(SteamShortcut sc) =>
        sc.IsManagedBySteamSync &&
        (sc.Tags.Contains(UninstalledTag) || sc.Tags.Contains("Installing")) &&
        !sc.Tags.Contains(InstalledTag);

    private static bool CanBuildLiveAdd(DetectedGame game) =>
        game.SteamAppId >= 0x80000000 &&
        !string.IsNullOrWhiteSpace(game.SourcePlatform) && !string.IsNullOrWhiteSpace(game.SourceId) &&
        !string.IsNullOrWhiteSpace(game.Title) && !string.IsNullOrWhiteSpace(game.ExePath) &&
        !new[] { game.Title, game.ExePath, game.StartDir, game.LaunchArguments, game.IconPath }
            .Any(value => value?.Contains('\0') == true);

    private static bool HasLiveAddConflict(DetectedGame game, Entry target,
        IEnumerable<SteamShortcut> activeShortcuts, IEnumerable<LiveAdd> records) =>
        activeShortcuts.Any(sc => Titles(game).Contains(sc.AppName, StringComparer.OrdinalIgnoreCase) ||
            SamePath(sc.Exe, target.Exe) && sc.LaunchOptions == target.Arguments) ||
        records.Any(r => string.Equals(r.Target.Title, target.Title, StringComparison.OrdinalIgnoreCase) ||
            SamePath(r.Target.Exe!, target.Exe) && r.Target.Arguments == target.Arguments);

    private static (Entry Target, Entry? Supplied) BuildLiveTarget(DetectedGame game, string source,
        IReadOnlyDictionary<string, (string Exe, string StartDir, string Arguments)>? customPlays)
    {
        var supplied = Desired(game, source) with { Scope = ScopeOf(game) };
        if (customPlays != null && !game.ManualLaunch && customPlays.TryGetValue(source, out var custom))
            return (supplied with { Exe = custom.Exe, StartDir = custom.StartDir, Arguments = custom.Arguments }, supplied);
        return (supplied, null);
    }

    private static string SourceOf(DetectedGame game) =>
        (string.IsNullOrEmpty(game.SourcePlatform) ? game.Platform : game.SourcePlatform) + ":" + game.SourceId;

    private static HashSet<uint> RemovedIds(LiveState state)
    {
        var activeAdds = state.Adds.Where(a => a.Actual.HasValue).Select(a => a.Actual!.Value).ToHashSet();
        return state.Removes.Where(r => !activeAdds.Contains(r.Id)).Select(r => r.Id).ToHashSet();
    }

    private LiveState ReadLive()
    {
        if (ShortcutsVdfWriter.ReadExisting(_live) is not { } bytes) return new([], []);
        var trimmed = bytes.AsSpan().TrimStart(" \t\r\n"u8);
        LiveState? state;
        if (trimmed.Length > 0 && trimmed[0] == (byte)'[')
        {
            var legacy = JsonSerializer.Deserialize<List<LiveAdd>>(bytes);
            state = legacy == null ? null : new LiveState(legacy, []);
        }
        else
        {
            state = JsonSerializer.Deserialize<LiveState>(bytes);
        }
        var addIds = new HashSet<uint>();
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var removeIds = new HashSet<uint>();
        if (state?.Adds == null || state.Removes == null ||
            state.Adds.Any(r => r?.Target == null || r.Requested == 0 ||
                string.IsNullOrWhiteSpace(r.Target.Source) || string.IsNullOrWhiteSpace(r.Target.Title) ||
                string.IsNullOrWhiteSpace(r.Target.Exe) || !sources.Add(r.Target.Source) ||
                r.Actual is uint id && (id < 0x80000000 || !addIds.Add(id))) ||
            state.Removes.Any(r => r == null || r.Id < 0x80000000 ||
                string.IsNullOrWhiteSpace(r.Source) || string.IsNullOrWhiteSpace(r.Title) ||
                !removeIds.Add(r.Id)))
            throw new InvalidDataException("Invalid SteamSync live shortcut record. Review before syncing.");
        return state;
    }

    private void SaveLive(LiveState state)
    {
        if (state.Adds.Count == 0 && state.Removes.Count == 0)
        {
            ShortcutsVdfWriter.TryDelete(_live);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = _live + "." + Guid.NewGuid().ToString("N");
        try
        {
            ShortcutsVdfWriter.WriteDurable(temp, JsonSerializer.SerializeToUtf8Bytes(state));
            File.Move(temp, _live, overwrite: true);
        }
        finally { ShortcutsVdfWriter.TryDelete(temp); }
    }

    private static bool SamePath(string value, string? expected) =>
        string.Equals(value.Trim('"'), expected?.Trim('"'), StringComparison.OrdinalIgnoreCase);

    private static bool Matches(SteamShortcut sc, Entry target) =>
        sc.AppName == target.Title && SamePath(sc.Exe, target.Exe) &&
        SamePath(sc.StartDir, target.StartDir) && sc.LaunchOptions == target.Arguments;

    private static (uint Id, string Title, Entry? Target, LiveAdd? FromAdd)? FindRemovableTarget(
        DetectedGame game, ILookup<uint, SteamShortcut> byId, Dictionary<uint, Entry> entries,
        LiveState state, HashSet<uint> removedIds, Func<string, string?, bool> isSourceEnabled)
    {
        var platform = string.IsNullOrEmpty(game.SourcePlatform) ? game.Platform : game.SourcePlatform;
        if (!IsDisappearedCustom(game, platform) || string.IsNullOrWhiteSpace(game.SourceId)) return null;
        string source = SourceOf(game);
        var liveAdd = state.Adds.Find(r => string.Equals(r.Target.Source, source, StringComparison.OrdinalIgnoreCase));
        if (liveAdd != null)
        {
            if (liveAdd.Actual is not uint liveId || liveId < 0x80000000) return null;
            if (!isSourceEnabled(source, liveAdd.Target.Scope ?? ScopeOf(game))) return null;
            if (entries.TryGetValue(liveId, out var occupant) && !removedIds.Contains(liveId) &&
                !string.Equals(occupant.Source, source, StringComparison.OrdinalIgnoreCase))
                return null;
            if (string.IsNullOrWhiteSpace(liveAdd.Target.Title)) return null;
            return (liveId, liveAdd.Target.Title, liveAdd.Target, liveAdd);
        }
        var activeEntries = entries.Where(e => !removedIds.Contains(e.Key))
            .ToDictionary(e => e.Key, e => e.Value);
        var present = PresentSources(activeEntries, byId)[source].ToList();
        if (present.Count != 1) return null;
        uint id = present[0];
        if (id < 0x80000000 || byId[id].Count() != 1) return null;
        var sc = byId[id].First();
        var owner = activeEntries[id];
        if (!sc.IsManagedBySteamSync || string.IsNullOrWhiteSpace(owner.Source) ||
            !isSourceEnabled(owner.Source, owner.Scope) ||
            string.IsNullOrWhiteSpace(owner.Title) || sc.AppName != owner.Title)
            return null;
        return (id, owner.Title, null, null);
    }

    internal bool HasRemovableLive(IReadOnlyList<DetectedGame> games, Func<string, string?, bool> isSourceEnabled)
    {
        if (ShortcutsVdfWriter.ReadExisting(_pending) != null || File.Exists(path + ".steamsync.displaced"))
            return false;
        var bytes = ShortcutsVdfWriter.ReadExisting(path);
        if (bytes == null && (File.Exists(path + ".bak") || File.Exists(_state)))
            return false;
        var byId = (bytes == null ? [] : ShortcutsVdfParser.Parse(bytes)).ToLookup(sc => sc.AppId);
        var entries = ReadJournal(_state)?.Entries ?? [];
        var state = ReadLive();
        var removedIds = RemovedIds(state);
        return games.Any(game => FindRemovableTarget(game, byId, entries, state, removedIds, isSourceEnabled) != null);
    }

    private static (uint Id, string Title, PlayCommand? CustomPlay)? FindReplaceableTarget(
        DetectedGame game, ILookup<uint, SteamShortcut> byId, Dictionary<uint, Entry> entries,
        LiveState state, HashSet<uint> removedIds, Func<string, string?, bool> isSourceEnabled)
    {
        if (!game.IsSelected || !game.IsInstalled || game.IsInstalling || string.IsNullOrWhiteSpace(game.SourceId))
            return null;
        string source = SourceOf(game);
        if (state.Adds.Any(r => string.Equals(r.Target.Source, source, StringComparison.OrdinalIgnoreCase)))
            return null;
        var activeEntries = entries.Where(e => !removedIds.Contains(e.Key))
            .ToDictionary(e => e.Key, e => e.Value);
        var present = PresentSources(activeEntries, byId)[source].ToList();
        if (present.Count != 1) return null;
        uint id = present[0];
        if (id < 0x80000000 || byId[id].Count() != 1) return null;
        var sc = byId[id].First();
        var owner = activeEntries[id];
        if (!IsUninstalledShortcut(sc) || sc.IsHidden && !owner.HiddenByUs ||
            string.IsNullOrWhiteSpace(owner.Source) || !isSourceEnabled(owner.Source, owner.Scope) ||
            string.IsNullOrWhiteSpace(owner.Title) || sc.AppName != owner.Title)
            return null;
        return (id, owner.Title, owner.CustomPlay);
    }

    // Run on a worker. Keep the thread-affine profile mutex on its acquiring
    // thread during the bounded debugger call, including the final receipt write.
    internal (int Removed, string? Reason, Dictionary<string, (string Exe, string StartDir, string Arguments)> CustomPlays) RemoveLive(
        IReadOnlyList<DetectedGame> games, Func<uint, string, CancellationToken, Task<bool>> remove,
        Func<string, string?, bool> isSourceEnabled, Dictionary<uint, uint>? map, CancellationToken ct,
        IReadOnlyList<DetectedGame>? replaceableInstalled = null) =>
        WithProfileLock<(int, string?, Dictionary<string, (string, string, string)>)>(() =>
    {
        if (ShortcutsVdfWriter.ReadExisting(_pending) != null || File.Exists(path + ".steamsync.displaced"))
            throw new IOException("Pending shortcut recovery.");
        var bytes = ShortcutsVdfWriter.ReadExisting(path);
        if (bytes == null && (File.Exists(path + ".bak") || File.Exists(_state)))
            throw new IOException("Missing shortcut file.");
        var shortcuts = bytes == null ? [] : ShortcutsVdfParser.Parse(bytes);
        var byId = shortcuts.ToLookup(sc => sc.AppId);
        var entries = ReadJournal(_state)?.Entries ?? [];
        var state = ReadLive();
        var customPlays = new Dictionary<string, (string Exe, string StartDir, string Arguments)>(StringComparer.OrdinalIgnoreCase);
        int removed = 0;
        string? reason = null;
        foreach (var game in games)
        {
            ct.ThrowIfCancellationRequested();
            var platform = string.IsNullOrEmpty(game.SourcePlatform) ? game.Platform : game.SourcePlatform;
            if (!IsDisappearedCustom(game, platform) || string.IsNullOrWhiteSpace(game.SourceId)) continue;
            string source = SourceOf(game);
            var liveAdd = state.Adds.Find(r => string.Equals(r.Target.Source, source, StringComparison.OrdinalIgnoreCase));
            if (liveAdd != null && liveAdd.Actual == null)
            {
                if (isSourceEnabled(source, liveAdd.Target.Scope ?? ScopeOf(game)))
                    reason = "Steam did not confirm an earlier addition";
                continue;
            }
            var removedIds = RemovedIds(state);
            var target = FindRemovableTarget(game, byId, entries, state, removedIds, isSourceEnabled);
            if (target is not { } match)
            {
                var activeEntries = entries.Where(e => !removedIds.Contains(e.Key))
                    .ToDictionary(e => e.Key, e => e.Value);
                var present = PresentSources(activeEntries, byId)[source].ToList();
                if (present.Count == 1 && byId[present[0]].Count() == 1 &&
                    byId[present[0]].First() is { IsManagedBySteamSync: true } sc &&
                    isSourceEnabled(activeEntries[present[0]].Source!, activeEntries[present[0]].Scope) &&
                    sc.AppName != activeEntries[present[0]].Title)
                    reason = "shortcut name changed in Steam";
                continue;
            }
            if (!remove(match.Id, match.Title, ct).GetAwaiter().GetResult())
            {
                reason = "Steam debugger unavailable, profile changed or removal not confirmed";
                continue;
            }
            state.Removes.RemoveAll(r => r.Id == match.Id);
            state.Removes.Add(new LiveRemove(match.Id, source, match.Title, match.Target));
            if (match.FromAdd != null) state.Adds.Remove(match.FromAdd);
            SaveLive(state);
            map?.Remove(game.SteamAppId);
            removed++;
        }
        if (replaceableInstalled != null)
        {
            foreach (var game in replaceableInstalled)
            {
                ct.ThrowIfCancellationRequested();
                if (!game.IsSelected || !game.IsInstalled || game.IsInstalling || string.IsNullOrWhiteSpace(game.SourceId))
                    continue;
                string source = SourceOf(game);
                var removedIds = RemovedIds(state);
                var match = FindReplaceableTarget(game, byId, entries, state, removedIds, isSourceEnabled);
                if (match is not { } target)
                {
                    if (!state.Adds.Any(r => string.Equals(r.Target.Source, source, StringComparison.OrdinalIgnoreCase)))
                    {
                        var activeEntries = entries.Where(e => !removedIds.Contains(e.Key))
                            .ToDictionary(e => e.Key, e => e.Value);
                        var present = PresentSources(activeEntries, byId)[source].ToList();
                        if (present.Count == 1 && byId[present[0]].Count() == 1 &&
                            byId[present[0]].First() is { } sc && IsUninstalledShortcut(sc) &&
                            (!sc.IsHidden || activeEntries[present[0]].HiddenByUs) &&
                            isSourceEnabled(activeEntries[present[0]].Source!, activeEntries[present[0]].Scope) &&
                            sc.AppName != activeEntries[present[0]].Title)
                            reason = "shortcut name changed in Steam";
                    }
                    continue;
                }
                if (!CanBuildLiveAdd(game))
                {
                    reason = "missing launch details or a conflicting shortcut ID";
                    continue;
                }
                var activeShortcuts = shortcuts.Where(sc => sc.AppId != target.Id && !removedIds.Contains(sc.AppId)).ToList();
                var activeEntries2 = entries.Where(e => e.Key != target.Id && !removedIds.Contains(e.Key)).ToList();
                var reserved = activeShortcuts.Select(sc => sc.AppId).Concat(activeEntries2.Select(e => e.Key))
                    .Concat(state.Adds.Select(r => r.Actual ?? 0)).ToHashSet();
                if (reserved.Contains(game.SteamAppId))
                {
                    reason = "missing launch details or a conflicting shortcut ID";
                    continue;
                }
                var pendingCustom = target.CustomPlay != null && !game.ManualLaunch
                    ? new Dictionary<string, (string, string, string)>(StringComparer.OrdinalIgnoreCase)
                        { [source] = (target.CustomPlay.Exe, target.CustomPlay.StartDir, target.CustomPlay.Arguments) }
                    : null;
                var (replacement, _) = BuildLiveTarget(game, source, pendingCustom);
                if (HasLiveAddConflict(game, replacement, activeShortcuts, state.Adds))
                {
                    reason = "a similar shortcut already exists";
                    continue;
                }
                if (!remove(target.Id, target.Title, ct).GetAwaiter().GetResult())
                {
                    reason = "Steam debugger unavailable, profile changed or removal not confirmed";
                    continue;
                }
                state.Removes.RemoveAll(r => r.Id == target.Id);
                state.Removes.Add(new LiveRemove(target.Id, source, target.Title, null));
                SaveLive(state);
                if (pendingCustom != null)
                    customPlays[source] = pendingCustom[source];
                map?.Remove(game.SteamAppId);
                removed++;
            }
        }
        return (removed, reason, customPlays);
    });

    // Run on a worker. Keep the thread-affine profile mutex on its acquiring
    // thread during the bounded debugger call, including the final receipt write.
    internal (int Added, string? Reason) AddLive(List<DetectedGame> games,
        Func<SteamShortcut, uint[], CancellationToken, Task<uint?>> add, Dictionary<uint, uint> map,
        CancellationToken ct,
        IReadOnlyDictionary<string, (string Exe, string StartDir, string Arguments)>? customPlays = null) =>
        WithProfileLock<(int, string?)>(() =>
    {
        if (ShortcutsVdfWriter.ReadExisting(_pending) != null || File.Exists(path + ".steamsync.displaced"))
            throw new IOException("Pending shortcut recovery.");
        var bytes = ShortcutsVdfWriter.ReadExisting(path);
        if (bytes == null && (File.Exists(path + ".bak") || File.Exists(_state)))
            throw new IOException("Missing shortcut file.");
        var shortcuts = bytes == null ? [] : ShortcutsVdfParser.Parse(bytes);
        var entries = ReadJournal(_state)?.Entries ?? [];
        var state = ReadLive();
        var records = state.Adds;
        var removedIds = RemovedIds(state);
        var activeShortcuts = shortcuts.Where(sc => !removedIds.Contains(sc.AppId)).ToList();
        var activeEntries = entries.Where(e => !removedIds.Contains(e.Key)).ToList();
        var reserved = activeShortcuts.Select(sc => sc.AppId).Concat(activeEntries.Select(e => e.Key))
            .Concat(records.Select(r => r.Actual ?? 0)).ToHashSet();
        var existing = activeEntries.Select(e => e.Value.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int added = 0;
        string? reason = null;
        foreach (var game in games)
        {
            ct.ThrowIfCancellationRequested();
            string source = SourceOf(game);
            if (!game.IsSelected || !game.IsInstalled || game.IsInstalling || existing.Contains(source)) continue;
            var prior = records.Find(r => string.Equals(r.Target.Source, source, StringComparison.OrdinalIgnoreCase));
            if (prior != null)
            {
                if (prior.Actual == null) reason = "Steam did not confirm an earlier addition";
                continue;
            }
            if (!CanBuildLiveAdd(game) || reserved.Contains(game.SteamAppId))
            {
                reason = "missing launch details or a conflicting shortcut ID";
                continue;
            }
            var (target, supplied) = BuildLiveTarget(game, source, customPlays);
            if (HasLiveAddConflict(game, target, activeShortcuts, records))
            {
                reason = "a similar shortcut already exists";
                continue;
            }
            var shortcut = new SteamShortcut
            {
                AppId = game.SteamAppId, AppName = game.Title, Exe = target.Exe!,
                StartDir = target.StartDir!, LaunchOptions = target.Arguments!,
                OpenVr = target.Vr!.Value, Icon = game.IconPath ?? ""
            };
            // A timeout or crash after sending must never cause a blind retry.
            records.Add(new LiveAdd(game.SteamAppId, null, target, supplied));
            SaveLive(state);
            var actual = add(shortcut, [.. reserved], ct).GetAwaiter().GetResult();
            if (actual == 0)
            {
                records.RemoveAt(records.Count - 1);
                SaveLive(state);
                return (added, "Steam debugger unavailable, profile changed or request declined");
            }
            if (actual is not >= 0x80000000 || !reserved.Add(actual.Value))
                return (added, "Steam did not confirm a new shortcut ID");
            records[^1] = records[^1] with { Actual = actual };
            SaveLive(state);
            map[game.SteamAppId] = actual.Value;
            added++;
        }
        return (added, reason);
    });

    internal (int Updated, string? Reason) ApplyLiveSortAs(IReadOnlyList<DetectedGame> games,
        bool sortUninstalledLast, Func<uint, string, string, CancellationToken, Task<bool>> setSortAs,
        Func<string, string?, bool> isSourceEnabled, CancellationToken ct) =>
        WithProfileLock<(int, string?)>(() =>
    {
        if (ShortcutsVdfWriter.ReadExisting(_pending) != null || File.Exists(path + ".steamsync.displaced"))
            throw new IOException("Pending shortcut recovery.");
        var bytes = ShortcutsVdfWriter.ReadExisting(path);
        if (bytes == null) return (0, null);
        var byId = ShortcutsVdfParser.Parse(bytes).ToLookup(sc => sc.AppId);
        var entries = ReadJournal(_state)?.Entries ?? [];
        var state = ReadLive();
        var removedIds = RemovedIds(state);
        var activeEntries = entries.Where(e => !removedIds.Contains(e.Key))
            .ToDictionary(e => e.Key, e => e.Value);
        var present = PresentSources(activeEntries, byId);
        int updated = 0;
        string? reason = null;
        foreach (var game in games)
        {
            ct.ThrowIfCancellationRequested();
            if (!game.IsSelected || string.IsNullOrWhiteSpace(game.SourceId)) continue;
            string source = SourceOf(game);
            if (state.Adds.Any(r => string.Equals(r.Target.Source, source, StringComparison.OrdinalIgnoreCase)))
                continue;
            var matches = present[source].ToList();
            if (matches.Count != 1) continue;
            uint id = matches[0];
            if (id < 0x80000000 || byId[id].Count() != 1) continue;
            var sc = byId[id].First();
            var owner = activeEntries[id];
            if (!sc.IsManagedBySteamSync || sc.IsHidden ||
                string.IsNullOrWhiteSpace(owner.Source) || !isSourceEnabled(owner.Source, owner.Scope) ||
                string.IsNullOrWhiteSpace(owner.Title) || sc.AppName != owner.Title)
                continue;

            string? target = null;
            if (IsUninstalledShortcut(sc) && !game.IsInstalled)
            {
                var desired = DesiredSortAs(game, sc.AppName, sortUninstalledLast);
                if (desired != null)
                {
                    if (sc.SortAs != desired && (string.IsNullOrEmpty(sc.SortAs) || sc.SortAs == owner.SortAs))
                        target = desired;
                }
                else if (owner.SortAs != null && sc.SortAs == owner.SortAs)
                {
                    target = "";
                }
            }
            else if (game.IsInstalled && sc.Tags.Contains(InstalledTag) &&
                     owner.SortAs != null && sc.SortAs == owner.SortAs)
            {
                target = "";
            }
            if (target == null || target.Contains('\0')) continue;
            if (!setSortAs(id, owner.Title, target, ct).GetAwaiter().GetResult())
            {
                reason = "Steam debugger unavailable, profile changed or SetShortcutSortAs unsupported";
                break;
            }
            updated++;
        }
        return (updated, reason);
    });

    private bool ReconcileLive(LiveState state, List<SteamShortcut> shortcuts)
    {
        bool changed = false;
        var byId = shortcuts.ToLookup(sc => sc.AppId);
        var present = PresentSources(_entries, byId);
        var activeAddIds = state.Adds.Where(r => r.Actual.HasValue).Select(r => r.Actual!.Value).ToHashSet();

        foreach (var rem in state.Removes.ToArray())
        {
            var matches = byId[rem.Id].ToList();
            if (activeAddIds.Contains(rem.Id))
            {
                if (_entries.TryGetValue(rem.Id, out var prev) &&
                    string.Equals(prev.Source, rem.Source, StringComparison.OrdinalIgnoreCase))
                {
                    _entries.Remove(rem.Id);
                    _stateChanged = true;
                }
                state.Removes.Remove(rem);
                changed = true;
                continue;
            }
            if (matches.Count == 0)
            {
                if (_entries.TryGetValue(rem.Id, out var owner) &&
                    string.Equals(owner.Source, rem.Source, StringComparison.OrdinalIgnoreCase))
                {
                    _entries.Remove(rem.Id);
                    _stateChanged = true;
                    _changes.Removed++;
                }
                state.Removes.Remove(rem);
                changed = true;
                continue;
            }
            if (matches.Count == 1)
            {
                var sc = matches[0];
                bool ownedCommitted = _entries.TryGetValue(rem.Id, out var owner) &&
                    string.Equals(owner.Source, rem.Source, StringComparison.OrdinalIgnoreCase) &&
                    present[rem.Source].Count() == 1 && sc.IsManagedBySteamSync;
                bool ownedLiveAdd = !_entries.ContainsKey(rem.Id) && rem.Target != null && Matches(sc, rem.Target);
                if (ownedCommitted || ownedLiveAdd)
                {
                    Remove(shortcuts, sc, rem.Id);
                    state.Removes.Remove(rem);
                    changed = true;
                    continue;
                }
            }
            _blockedLive.Add(rem.Source);
            _changes.Errors.Add($"Could not verify the removed live shortcut for {rem.Title}. Check it in Steam before retrying.");
        }

        byId = shortcuts.ToLookup(sc => sc.AppId);
        foreach (var record in state.Adds.ToArray())
        {
            var target = record.Target;
            var matches = byId[record.Actual ?? 0].ToList();
            if (record.Actual is uint known && _entries.TryGetValue(known, out var saved) &&
                saved.Source == target.Source)
            {
                // A previous commit succeeded before receipt cleanup.
                state.Adds.Remove(record);
                changed = true;
                continue;
            }
            if (record.Actual is uint id && matches.Count == 1 && Matches(matches[0], target) &&
                !_entries.ContainsKey(id) && !_entries.Values.Any(e =>
                    string.Equals(e.Source, target.Source, StringComparison.OrdinalIgnoreCase)))
            {
                var sc = matches[0];
                if (!sc.IsManagedBySteamSync) sc.Tags.Add(SteamSyncTag);
                if (!sc.Tags.Contains(InstalledTag)) sc.Tags.Add(InstalledTag);
                bool addVr = sc.OpenVr == 1 && !sc.Tags.Contains("VR");
                if (addVr) sc.Tags.Add("VR");
                var journalEntry = record.Supplied ?? (target with { Exe = sc.Exe, StartDir = sc.StartDir });
                Save(id, journalEntry with { Vr = sc.OpenVr, AddedVrTag = addVr });
                _changes.ChangedAppIds.Add(record.Requested);
                _changes.Updated++;
            }
            else if (matches.Count != 0 || shortcuts.Any(sc =>
                string.Equals(sc.AppName, target.Title, StringComparison.OrdinalIgnoreCase) ||
                SamePath(sc.Exe, target.Exe)))
            {
                _blockedLive.Add(target.Source!);
                _changes.Errors.Add($"Could not verify the live shortcut for {target.Title}. Check it in Steam before retrying.");
                continue;
            }
            // If Steam exited without persisting the addition, the normal merge can create it.
            state.Adds.Remove(record);
            changed = true;
        }
        return changed;
    }
}
