using System.Diagnostics;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using SteamSync.Core.Logging;

[assembly: InternalsVisibleTo("SteamSync.Core.Tests")]

namespace SteamSync.Core.Steam;

/// <summary>Allows Force Sync to be exercised without touching a running client.</summary>
public interface ISteamProcess
{
    bool IsRunning();
    Task<bool> StopAsync(SyncLogger logger);
    bool Launch(SyncLogger logger);
}

public sealed class SteamProcessManager(string steamRoot) : ISteamProcess
{
    private readonly string _executable = Path.GetFullPath(Path.Combine(steamRoot, "steam.exe"));

    public bool IsRunning()
    {
        if (!File.Exists(_executable)) return false;
        var targets = Snapshot();
        foreach (var target in targets) target.Dispose();
        return targets.Count != 0;
    }

    private List<Process> Snapshot()
    {
        var processes = Process.GetProcessesByName("steam");
        var targets = new List<Process>();
        try
        {
            foreach (var process in processes)
            {
                if (MatchesTarget(() => process.HasExited, () => process.MainModule?.FileName, _executable))
                    targets.Add(process);
            }
            return targets;
        }
        catch
        {
            targets.Clear();
            throw;
        }
        finally
        {
            foreach (var process in processes)
                if (!targets.Contains(process)) process.Dispose();
        }
    }

    // HasExited opens and retains the process handle. Only a confirmed exit is safe to ignore.
    internal static bool MatchesTarget(Func<bool> exited, Func<string?> imagePath, string executable)
    {
        for (int attempt = 0; ; attempt++)
        {
            if (exited()) return false;
            try
            {
                var path = imagePath() ?? throw new InvalidOperationException("Cannot verify Steam's executable path.");
                return string.Equals(path, executable, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                if (exited()) return false;
                if (attempt >= 2 || ex is not Win32Exception { NativeErrorCode: 299 }) throw;
                Thread.Sleep(50);
            }
        }
    }

    public async Task<bool> StopAsync(SyncLogger logger)
    {
        var targets = Snapshot();
        try
        {
            if (targets.Count == 0) return true;
            logger.Log("ForceSync", "Requesting Steam shutdown.");
            using var request = Process.Start(new ProcessStartInfo(_executable, "-shutdown") { UseShellExecute = false });
            // Wait on the verified clients. Never kill a replacement client that starts in the meantime.
            if (!await WaitForExitAsync(targets, 15))
            {
                logger.Log("ForceSync", "Stopping remaining verified clients after 15 seconds.");
                foreach (var target in targets)
                {
                    try { if (!target.HasExited) target.Kill(); }
                    catch (Exception ex) when ((ex is InvalidOperationException or Win32Exception) && target.HasExited) { }
                }
                if (!await WaitForExitAsync(targets, 10)) return false;
            }
            return !IsRunning();
        }
        finally
        {
            foreach (var target in targets) target.Dispose();
        }
    }

    private static async Task<bool> WaitForExitAsync(List<Process> targets, int seconds)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        try
        {
            await Task.WhenAll(targets.Select(p => p.WaitForExitAsync(timeout.Token)));
            return true;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { return false; }
    }

    public bool Launch(SyncLogger logger)
    {
        if (IsRunning()) return true;
        logger.Log("ForceSync", "Relaunching Steam.");
        using var process = Process.Start(new ProcessStartInfo(_executable) { UseShellExecute = false });
        return process != null;
    }
}
