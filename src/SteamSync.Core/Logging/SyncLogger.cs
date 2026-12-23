using System.Collections.ObjectModel;
using System.Threading.Channels;

namespace SteamSync.Core.Logging;

/// <summary>
/// Centralized, thread-safe logger for SteamSync.
/// Maintains an in-memory log buffer (ObservableCollection for UI binding)
/// and simultaneously writes to a log file on disk.
/// </summary>
public class SyncLogger : IAsyncDisposable
{
    private readonly object _lock = new();
    private readonly List<string> _logLines = new();
    private readonly Action<Action>? _post;
    private readonly Channel<string>? _fileQueue;
    private readonly Task _writer = Task.CompletedTask;
    private int _skipped;

    /// <summary>
    /// Observable log lines for UI binding. Must be updated on the UI thread.
    /// </summary>
    public ObservableCollection<string> LogLines { get; } = new();

    /// <summary>
    /// Full log text for clipboard copy.
    /// </summary>
    public string FullLogText
    {
        get
        {
            lock (_lock)
            {
                return string.Join(Environment.NewLine, _logLines);
            }
        }
    }

    /// <param name="writeToDisk">Only the desktop session opts into file logging.</param>
    /// <param name="post">Nonblocking FIFO post to the UI thread, for both add and clear.</param>
    public SyncLogger(bool writeToDisk = false, Action<Action>? post = null)
        : this(post, writeToDisk ? OpenSessionLog : null) { }

    internal SyncLogger(Action<Action>? post, Func<TextWriter>? openWriter)
    {
        _post = post;
        if (openWriter == null) return;
        _fileQueue = Channel.CreateBounded<string>(new BoundedChannelOptions(5000) { SingleReader = true });
        _writer = Task.Run(() => WriteLogAsync(openWriter, _fileQueue.Reader));
        Log("=== SteamSync Session Started ===");
    }

    private static TextWriter OpenSessionLog()
    {
        var appData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SteamSync");
        Directory.CreateDirectory(appData);
        return new StreamWriter(Path.Combine(appData, "steamsync.log"), append: false);
    }

    private async Task WriteLogAsync(Func<TextWriter> openWriter, ChannelReader<string> reader)
    {
        try
        {
            using var output = openWriter();
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                for (int i = 0; i < 256 && reader.TryRead(out var line); i++)
                    output.WriteLine(line);
                var skipped = Interlocked.Exchange(ref _skipped, 0);
                if (skipped > 0) output.WriteLine($"[Logger] File queue full. Skipped {skipped} lines.");
                output.Flush();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _fileQueue!.Writer.TryComplete();
            while (reader.TryRead(out _)) { }
            Log("Logger", $"File logging unavailable. {ex.Message}");
        }
    }

    public ValueTask DisposeAsync()
    {
        _fileQueue?.Writer.TryComplete();
        return new ValueTask(_writer);
    }

    /// <summary>
    /// Logs a message with timestamp.
    /// </summary>
    public void Log(string message)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}";

        lock (_lock)
        {
            if (_logLines.Count >= 5000) _logLines.RemoveRange(0, 500);
            _logLines.Add(line);
            if (_fileQueue != null && !_fileQueue.Writer.TryWrite(line))
                Interlocked.Increment(ref _skipped);
            // Post while serialized so Clear cannot overtake earlier lines.
            void AddLine()
            {
                if (LogLines.Count >= 300) LogLines.RemoveAt(0);
                LogLines.Add(line);
            }
            if (_post == null) AddLine();
            else _post(AddLine);
        }

        System.Diagnostics.Debug.WriteLine(line);
    }

    /// <summary>
    /// Logs a message with a category prefix.
    /// </summary>
    public void Log(string category, string message)
    {
        Log($"[{category}] {message}");
    }

    /// <summary>
    /// Logs an error with exception details.
    /// </summary>
    public void LogError(string category, string message, Exception? ex = null)
    {
        var errorMsg = ex != null ? $"{message}: {ex.Message}" : message;
        Log($"[{category}] ERROR: {errorMsg}");
    }

    /// <summary>
    /// Clears all log lines from memory and the observable collection.
    /// </summary>
    public void Clear()
    {
        lock (_lock)
        {
            _logLines.Clear();
            if (_post == null) LogLines.Clear();
            else _post(LogLines.Clear);
        }
    }
}
