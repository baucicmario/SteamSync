using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SteamSync.Core.Models;
using static SteamSync.Core.Steam.SteamInjectorService;

namespace SteamSync.Core.Steam;

/// <summary>One read/merge/write transaction for a single Steam profile.</summary>
internal sealed partial class ShortcutProfile(string path, Action<string, string, string>? replace = null)
{
    internal sealed class Changes
    {
        public Dictionary<uint, uint> Ids { get; } = [];
        public HashSet<uint> Native { get; } = [];
        public List<string> Errors { get; } = [];
        public List<string> Warnings { get; } = [];
        public HashSet<uint> ChangedAppIds { get; } = [];
        public int Added, Updated, Removed;
        public bool Written;
    }

    // Remember the values supplied by SteamSync, so external edits win on the next scan.
    private sealed record PlayCommand(string Exe, string StartDir, string Arguments);
    private sealed record Entry(string? Source = null, bool HiddenByUs = false, string? Title = null,
        string? Exe = null, string? StartDir = null, string? Arguments = null, uint? Vr = null,
        PlayCommand? CustomPlay = null, bool AddedVrTag = false, string? Scope = null,
        string? SortAs = null);

    private sealed record Journal(string Before, string After, Dictionary<uint, Entry> Entries);
    private readonly string _state = path + ".steamsync.json";
    private readonly string _pending = path + ".steamsync.pending";
    private readonly Changes _changes = new();
    private Dictionary<uint, Entry> _entries = [];
    private bool _stateChanged;

    private T WithProfileLock<T>(Func<T> operation)
    {
        // Serialize cooperating instances without creating lock files on every warm sync.
        string key = Fingerprint(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant()));
        using var mutex = new Mutex(false, "SteamSync-" + key);
        try
        {
            if (!mutex.WaitOne(0)) throw new IOException("Another sync is writing this profile.");
        }
        catch (AbandonedMutexException) { /* Acquired. Recover the previous transaction below. */ }

        try { return operation(); }
        finally { mutex.ReleaseMutex(); }
    }

    public Changes Sync(IReadOnlyList<DetectedGame> games, bool includeUninstalled, ISteamProcess steam,
        CancellationToken token, Func<string, string?, bool>? isSourceEnabled = null,
        SteamOwnership.Library? library = null, bool sortUninstalledLast = false) => WithProfileLock(() =>
        {
            var before = ShortcutsVdfWriter.ReadExisting(path);
            if (before == null && (File.Exists(path + ".bak") || File.Exists(_state)))
                throw new IOException("Missing shortcuts.vdf. Inspect and restore your backup before syncing.");
            var shortcuts = before == null ? [] : ShortcutsVdfParser.Parse(before);
            _entries = Recover(before);
            var liveState = ReadLive();
            bool liveChanged = false;
            if (liveState.Adds.Count != 0 || liveState.Removes.Count != 0)
            {
                if (steam.IsRunning()) throw new IOException("Steam is still saving live shortcuts.");
                liveChanged = ReconcileLive(liveState, shortcuts);
            }
            Merge(shortcuts, games, includeUninstalled, token, isSourceEnabled, library, sortUninstalledLast);
            token.ThrowIfCancellationRequested();

            var changed = _changes.Added != 0 || _changes.Updated != 0 || _changes.Removed != 0;
            if (!changed && !_stateChanged)
            {
                if (liveChanged) SaveLive(liveState);
                return _changes;
            }
            var after = changed ? ShortcutsVdfWriter.Serialize(shortcuts) : before;
            changed = after != null && !after.AsSpan().SequenceEqual(before);
            if (changed && steam.IsRunning())
                throw new IOException("Close Steam before changing shortcuts, or choose Force Sync.");

            var journal = new Journal(Fingerprint(before), Fingerprint(after), _entries);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = _pending + "." + Guid.NewGuid().ToString("N");
            try
            {
                ShortcutsVdfWriter.WriteDurable(temp, JsonSerializer.SerializeToUtf8Bytes(journal));
                File.Move(temp, _pending);
            }
            finally { ShortcutsVdfWriter.TryDelete(temp); }

            // Do not observe cancellation between preparing the journal and committing both files.
            try
            {
                if (changed)
                {
                    ShortcutsVdfWriter.Replace(path, before, after!, replace, steam);
                    if (Fingerprint(ShortcutsVdfWriter.ReadExisting(path)) != journal.After)
                        throw new IOException("Steam changed shortcuts.vdf during commit. Review the pending journal.");
                }
                else if (Fingerprint(ShortcutsVdfWriter.ReadExisting(path)) != journal.Before)
                    throw new ShortcutsVdfWriter.BeforeCommitException(new IOException("Steam changed shortcuts.vdf."));
            }
            catch (ShortcutsVdfWriter.BeforeCommitException)
            {
                ShortcutsVdfWriter.TryDelete(_pending);
                throw;
            }
            File.Move(_pending, _state, overwrite: true);
            if (liveChanged) SaveLive(liveState);
            _changes.Written = changed;
            return _changes;
        });

    private static string Fingerprint(byte[]? bytes) =>
        bytes == null ? "missing" : Convert.ToHexString(SHA256.HashData(bytes));

    private static Journal? ReadJournal(string file)
    {
        var bytes = ShortcutsVdfWriter.ReadExisting(file);
        if (bytes == null) return null;
        var journal = JsonSerializer.Deserialize<Journal>(bytes);
        if (journal?.Entries == null || journal.Entries.Values.Any(e => e == null))
            throw new InvalidDataException("Invalid SteamSync profile state. Restore it before syncing.");
        return journal;
    }

    // Deleted shortcuts still reserve their IDs, but only entries present in this
    // profile can compete for a source. Count hidden entries too to avoid guessing.
    private static ILookup<string, uint> PresentSources(Dictionary<uint, Entry> entries,
        ILookup<uint, SteamShortcut> byId) =>
        entries.Where(e => e.Value.Source != null && byId.Contains(e.Key))
            .ToLookup(e => e.Value.Source!, e => e.Key, StringComparer.OrdinalIgnoreCase);

    // Steam owns the running client's VDF. Never recover a journal, infer a legacy
    // match or reserve a new shortcut ID in the artwork-only path.
    internal Dictionary<uint, uint> ExistingArtworkIds(IReadOnlyList<DetectedGame> selected, CancellationToken ct)
    {
        var ids = new Dictionary<uint, uint>();
        if (ShortcutsVdfWriter.ReadExisting(_pending) != null)
            throw new IOException("Pending shortcut recovery. Retry after Steam exits.");
        var entries = ReadJournal(_state)?.Entries ?? [];
        if (ShortcutsVdfWriter.ReadExisting(path) is not { } bytes) return ids;
        var shortcuts = ShortcutsVdfParser.Parse(bytes).ToLookup(s => s.AppId);
        var liveState = ReadLive();
        var removedIds = RemovedIds(liveState);
        foreach (var removed in removedIds) entries.Remove(removed);
        var liveIds = new HashSet<uint>();
        foreach (var record in liveState.Adds)
            if (record.Actual is uint id && shortcuts[id].Count() == 1 &&
                Matches(shortcuts[id].First(), record.Target))
            {
                if (!entries.TryGetValue(id, out var existing))
                {
                    entries.Add(id, record.Target);
                    liveIds.Add(id);
                }
                else if (string.Equals(existing.Source, record.Target.Source, StringComparison.OrdinalIgnoreCase) &&
                    liveState.Removes.Any(r => r.Id == id && string.Equals(r.Source, record.Target.Source, StringComparison.OrdinalIgnoreCase)))
                {
                    entries[id] = record.Target;
                    liveIds.Add(id);
                }
            }
        var sources = PresentSources(entries, shortcuts);
        foreach (var group in selected.GroupBy(g => g.SteamAppId))
        {
            ct.ThrowIfCancellationRequested();
            if (group.Key == 0 || group.Count() != 1) continue;
            var game = group.First();
            if (string.IsNullOrWhiteSpace(game.SourceId)) continue;
            var matches = sources[game.SourcePlatform + ":" + game.SourceId];
            if (matches.Count() != 1) continue;
            var actual = matches.First();
            if (actual != 0 && shortcuts[actual].Count() == 1 &&
                shortcuts[actual].First() is { IsHidden: false } sc &&
                (sc.IsManagedBySteamSync || liveIds.Contains(actual)))
                ids.Add(group.Key, actual);
        }
        return ids;
    }

    private Dictionary<uint, Entry> Recover(byte[]? current)
    {
        var pending = ReadJournal(_pending);
        ShortcutsVdfWriter.FinishBackup(path, pending?.Before);
        if (pending != null)
        {
            var fingerprint = Fingerprint(current);
            if (fingerprint == pending.After) File.Move(_pending, _state, overwrite: true);
            else if (fingerprint == pending.Before) File.Delete(_pending);
            else throw new IOException("Steam changed shortcuts.vdf during an interrupted sync. Review the backup and pending journal.");
        }
        return ReadJournal(_state)?.Entries ?? [];
    }

    private void Save(uint id, Entry entry)
    {
        if (_entries.GetValueOrDefault(id) == entry) return;
        _entries[id] = entry;
        _stateChanged = true;
    }

    private void Merge(List<SteamShortcut> shortcuts, IReadOnlyList<DetectedGame> games, bool includeUninstalled,
        CancellationToken token, Func<string, string?, bool>? isSourceEnabled, SteamOwnership.Library? library,
        bool sortUninstalledLast)
    {
        var byId = shortcuts.ToLookup(s => s.AppId);
        var candidates = games.ToLookup(g => g.SteamAppId != 0 || string.IsNullOrWhiteSpace(g.ExePath)
            ? g.SteamAppId : AppIdGenerator.GenerateShortcutAppId(g.ExePath, g.Title));
        var known = PresentSources(_entries, byId);
        var legacy = shortcuts.Where(s => s.IsManagedBySteamSync && _entries.GetValueOrDefault(s.AppId)?.Source == null)
            .ToLookup(s => s.AppName, StringComparer.OrdinalIgnoreCase);
        var titles = games.SelectMany(g => Titles(g).Select(title => (title, game: g)))
            .ToLookup(pair => pair.title, pair => pair.game, StringComparer.OrdinalIgnoreCase);
        var accountedFor = new HashSet<uint>();

        foreach (var group in candidates)
        {
            token.ThrowIfCancellationRequested();
            uint id = group.Key;
            var game = group.First();
            bool eligible = game.IsSelected && (game.IsInstalled || includeUninstalled && game.IsOwned);
            if (id == 0)
            {
                foreach (var missing in group.Where(g => g.IsSelected && (g.IsInstalled || includeUninstalled && g.IsOwned)))
                    _changes.Warnings.Add($"No launch action for {missing.Title}.");
                continue;
            }

            var platform = string.IsNullOrEmpty(game.SourcePlatform) ? game.Platform : game.SourcePlatform;
            var source = string.IsNullOrEmpty(game.SourceId) ? null : platform + ":" + game.SourceId;
            if (source != null && _blockedLive.Contains(source)) continue;
            uint requested = id;
            if (source != null && known.Contains(source))
            {
                if (known[source].Count() != 1)
                {
                    _changes.Errors.Add($"Multiple Steam shortcuts are recorded for {game.Title}. Resolve the duplicate before syncing.");
                    continue;
                }
                id = known[source].Single();
            }
            else if (!byId.Contains(id) && source != null)
            {
                // Earlier versions recalculated the ID from the install command, independently of
                // the database. Never adopt another target based solely on a title.
                var options = Titles(game).SelectMany(t => legacy[t]).ToList();
                if (options.Count != 0)
                {
                    if (options.Count != 1 || titles[options[0].AppName].Count() != 1 ||
                        options[0].AppId == 0 || candidates.Contains(options[0].AppId) ||
                        !MatchesLegacyTarget(options[0], game, platform))
                    {
                        if (eligible) _changes.Errors.Add($"Ambiguous legacy shortcut for {game.Title}. Check its target and SteamSync tag in Steam before retrying.");
                        continue;
                    }
                    id = options[0].AppId;
                }
            }

            var matches = byId[id];
            var existing = matches.FirstOrDefault();
            var previous = _entries.GetValueOrDefault(id);

            // A deleted shortcut still reserves its ID for the recorded source.
            if (!accountedFor.Add(id) || group.Count() > 1 || matches.Count() > 1 || existing is { IsManagedBySteamSync: false } ||
                (previous?.Source != null && !string.Equals(previous.Source, source, StringComparison.OrdinalIgnoreCase)))
            {
                if (group.Any(g => g.IsSelected) || existing?.IsManagedBySteamSync == true)
                    _changes.Errors.Add($"Shortcut ID {id} is ambiguous or already in use. Left unchanged.");
                continue;
            }

            if (existing != null && string.IsNullOrWhiteSpace(previous?.Source) && !MatchesLegacyTarget(existing, game, platform))
            {
                _changes.Warnings.Add($"Cannot verify the target of shortcut {id} for {game.Title}. Left unchanged.");
                continue;
            }

            if (existing != null && (!game.IsSelected || IsDisappearedCustom(game, platform)))
            {
                if (existing.IsManagedBySteamSync && previous?.Source != null &&
                    string.Equals(previous.Source, source, StringComparison.OrdinalIgnoreCase) &&
                    (isSourceEnabled == null || isSourceEnabled(previous.Source, previous.Scope)))
                    Remove(shortcuts, existing, id);
                continue;
            }
            if (existing == null && IsDisappearedCustom(game, platform)) continue;

            if (game.IsSelected && library?.Contains(game) == true)
            {
                _changes.Native.Add(requested);
                // Only a unique, recorded source plus the SteamSync tag proves we own this entry.
                // Reversible hiding preserves the ID, manual launch edits and artwork after refunds.
                if (existing != null && previous?.Source != null &&
                    (isSourceEnabled == null || isSourceEnabled(previous.Source, previous.Scope)))
                    Hide(existing, previous);
                continue;
            }

            if (existing != null && !includeUninstalled && !game.IsInstalled)
            {
                Hide(existing, (previous ?? new Entry()) with { Source = source, Scope = ScopeOf(game) ?? previous?.Scope });
                continue;
            }
            if (!eligible) continue;

            if (string.IsNullOrWhiteSpace(game.ExePath))
            {
                _changes.Warnings.Add($"No launch action for {game.Title}.");
                continue;
            }

            var shortcut = existing ?? new SteamShortcut { AppId = id, Icon = game.IconPath ?? "", Tags = [SteamSyncTag] };
            bool updated = Apply(shortcut, game, source, existing == null ? null : previous, existing == null, sortUninstalledLast);
            if (existing == null) { shortcuts.Add(shortcut); _changes.Added++; }
            else if (updated) _changes.Updated++;
            if (existing == null || updated) _changes.ChangedAppIds.Add(requested);
            _changes.Ids.Add(requested, id);
        }

        // Remove omitted managed shortcuts only when their recorded ownership is unique and their source is enabled.
        var toRemove = new List<SteamShortcut>();
        foreach (var sc in shortcuts)
        {
            if (sc.AppId == 0 || accountedFor.Contains(sc.AppId) || byId[sc.AppId].Count() != 1 ||
                !_entries.TryGetValue(sc.AppId, out var owner) || string.IsNullOrWhiteSpace(owner.Source) ||
                known[owner.Source].Count() != 1 || !sc.IsManagedBySteamSync)
                continue;
            if (isSourceEnabled != null && !isSourceEnabled(owner.Source, owner.Scope))
                continue;
            toRemove.Add(sc);
        }
        foreach (var sc in toRemove) Remove(shortcuts, sc, sc.AppId);
    }

    private static string? ScopeOf(DetectedGame game) =>
        string.IsNullOrWhiteSpace(game.SourceScope) ? null : game.SourceScope;

    private void Remove(List<SteamShortcut> shortcuts, SteamShortcut shortcut, uint id)
    {
        shortcuts.Remove(shortcut);
        if (_entries.Remove(id)) _stateChanged = true;
        _changes.Removed++;
    }

    private static IEnumerable<string> Titles(DetectedGame game)
    {
        yield return game.Title;
        if (game.SourceTitle.Length > 0 && !string.Equals(game.SourceTitle, game.Title, StringComparison.OrdinalIgnoreCase))
            yield return game.SourceTitle;
    }

    private static bool MatchesLegacyTarget(SteamShortcut sc, DetectedGame game, string platform)
    {
        static bool Same(string? left, string? right) => !string.IsNullOrWhiteSpace(left) &&
            string.Equals(left.Trim('"'), right?.Trim('"'), StringComparison.OrdinalIgnoreCase);
        if ((game.IsInstalled || !string.IsNullOrWhiteSpace(sc.LaunchOptions)) &&
            Same(sc.Exe, game.ExePath) && string.Equals(sc.LaunchOptions, game.LaunchArguments ?? "", StringComparison.Ordinal))
            return true;
        if (Same(sc.Exe, game.InstallExe) && Same(sc.LaunchOptions, game.InstallArguments)) return true;
        string id = game.SourceId;
        if (!string.IsNullOrEmpty(id))
        {
            if (platform == "Ubisoft" &&
                (Same(sc.LaunchOptions, $"uplay://launch/{id}/0") || Same(sc.LaunchOptions, $"uplay://install/{id}")))
                return true;
            if (platform == "GOG" && Same(sc.Exe, game.ExePath) && Same(sc.LaunchOptions, id))
                return true;
        }
        if (string.IsNullOrWhiteSpace(id) || !sc.Tags.Contains(UninstalledTag)) return false;
        return platform switch
        {
            "BattleNet" => Same(sc.LaunchOptions, $"--game={id}"),
            "Ubisoft" => Same(sc.LaunchOptions, $"uplay://install/{id}"),
            "EA" => Same(sc.LaunchOptions, $"origin2://game/launch/?offerIds={id}"),
            "GOG" => sc.LaunchOptions.Contains($"/gameId={id} /command=installGame", StringComparison.OrdinalIgnoreCase),
            "Epic" => game.InstallArguments?.Contains("://store/p/", StringComparison.OrdinalIgnoreCase) == true &&
                sc.LaunchOptions.EndsWith(game.InstallArguments, StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private void Hide(SteamShortcut shortcut, Entry state)
    {
        if (shortcut.IsHidden) return; // No ownership claim on a pre-existing manual hide.
        shortcut.IsHidden = true;
        Save(shortcut.AppId, state with { HiddenByUs = true });
        _changes.Updated++;
    }

    private static Entry Desired(DetectedGame game, string? source)
    {
        string exe = game.ExePath!.Trim('"');
        var directory = string.IsNullOrWhiteSpace(game.StartDir) ? Path.GetDirectoryName(exe) : game.StartDir;
        return new Entry(source, false, game.Title, $"\"{exe}\"",
            $"\"{directory?.Trim('"')}\"",
            game.LaunchArguments ?? "", (game.ManualVR ?? game.IsVR) ? 1u : 0u);
    }

    private static string? DesiredSortAs(DetectedGame game, string displayTitle, bool sortUninstalledLast) =>
        sortUninstalledLast && !game.IsInstalled && !string.IsNullOrWhiteSpace(displayTitle)
            ? UninstalledSortPrefix + displayTitle : null;

    private bool Apply(SteamShortcut sc, DetectedGame game, string? source, Entry? old, bool added, bool sortUninstalledLast)
    {
        bool changed = false;
        var desired = Desired(game, source ?? old?.Source);
        var status = game.IsInstalled ? InstalledTag : game.IsInstalling ? "Installing" : UninstalledTag;
        bool transition = sc.Tags.Any(t => t is InstalledTag or UninstalledTag or "Installing" && t != status);

        var supplied = desired;
        var customPlay = old?.CustomPlay;
        if (transition && !game.IsInstalled && sc.Tags.Contains(InstalledTag) &&
            (old?.Exe == null || sc.Exe != old.Exe || sc.StartDir != old.StartDir || sc.LaunchOptions != old.Arguments))
            customPlay = new PlayCommand(sc.Exe, sc.StartDir, sc.LaunchOptions);
        if (game.IsInstalled && transition && customPlay != null && !game.ManualLaunch)
            desired = desired with { Exe = customPlay.Exe, StartDir = customPlay.StartDir, Arguments = customPlay.Arguments };
        if (!game.IsInstalled) supplied = supplied with { CustomPlay = customPlay };

        if (sc.IsHidden && old?.HiddenByUs == true) { sc.IsHidden = false; changed = true; }
        if (sc.AppName != desired.Title && (added || game.ManualTitle && old?.Title != null && desired.Title != old.Title || sc.AppName == old?.Title))
        {
            sc.AppName = desired.Title!;
            changed = true;
        }

        // Keep the command together. A user-supplied argument for one target is unsafe on another.
        var platform = string.IsNullOrEmpty(game.SourcePlatform) ? game.Platform : game.SourcePlatform;
        // Previous releases passed the product ID to the game binary as launch options.
        // Upgrade only the known generated argument, never arbitrary user switches.
        bool legacyAction = old?.Exe == null && MatchesLegacyTarget(sc, game, platform) &&
            (!game.IsInstalled && !string.IsNullOrEmpty(game.InstallArguments) ||
             game.IsInstalled && game.SourceId.Length > 0 &&
             (platform == "GOG" && sc.LaunchOptions.Trim('"') == game.SourceId ||
              platform == "Ubisoft" && sc.LaunchOptions.Trim('"') == $"uplay://launch/{game.SourceId}/0"));
        bool manualCommand = game.IsInstalled ? game.ManualLaunch : game.ManualInstall;
        if (added || transition || legacyAction || manualCommand && (old == null || old.Exe != desired.Exe || old.StartDir != desired.StartDir ||
                old.Arguments != desired.Arguments) ||
            (sc.Exe == old?.Exe && sc.StartDir == old.StartDir && sc.LaunchOptions == old.Arguments))
        {
            if (sc.Exe != desired.Exe) { sc.Exe = desired.Exe!; changed = true; }
            if (sc.StartDir != desired.StartDir) { sc.StartDir = desired.StartDir!; changed = true; }
            if (sc.LaunchOptions != desired.Arguments) { sc.LaunchOptions = desired.Arguments!; changed = true; }
        }
        bool vrOverrideChanged = game.ManualVR.HasValue && desired.Vr != old?.Vr;
        if (sc.OpenVr != desired.Vr && (added || vrOverrideChanged || sc.OpenVr == old?.Vr))
        {
            sc.OpenVr = desired.Vr!.Value;
            changed = true;
        }
        if (transition || !sc.Tags.Contains(status))
        {
            sc.Tags.RemoveAll(t => t is InstalledTag or UninstalledTag or "Installing");
            sc.Tags.Add(status);
            changed = true;
        }
        var ownsVrTag = old?.AddedVrTag == true && sc.Tags.Contains("VR");
        if ((added || vrOverrideChanged || old?.Vr != null && old.Vr != desired.Vr) && sc.OpenVr == 1 && !sc.Tags.Contains("VR"))
        {
            sc.Tags.Add("VR");
            ownsVrTag = true;
            changed = true;
        }
        if (ownsVrTag && sc.OpenVr == 0 && desired.Vr == 0)
        {
            sc.Tags.Remove("VR");
            ownsVrTag = false;
            changed = true;
        }
        var sortBase = string.IsNullOrWhiteSpace(sc.AppName) ? game.Title : sc.AppName;
        var desiredSortAs = DesiredSortAs(game, sortBase, sortUninstalledLast);
        string? suppliedSortAs = old?.SortAs;
        if (desiredSortAs != null)
        {
            if (sc.SortAs == desiredSortAs)
            {
                suppliedSortAs = desiredSortAs;
            }
            else if (added || string.IsNullOrEmpty(sc.SortAs) || sc.SortAs == old?.SortAs)
            {
                sc.SortAs = desiredSortAs;
                suppliedSortAs = desiredSortAs;
                changed = true;
            }
            else
            {
                suppliedSortAs = null;
            }
        }
        else if (old?.SortAs != null && sc.SortAs == old.SortAs)
        {
            sc.SortAs = "";
            suppliedSortAs = null;
            changed = true;
        }
        else
        {
            suppliedSortAs = null;
        }
        // Save our default separately from any command restored from Steam.
        Save(sc.AppId, supplied with { AddedVrTag = ownsVrTag, Scope = ScopeOf(game) ?? old?.Scope, SortAs = suppliedSortAs });
        return changed;
    }
}
