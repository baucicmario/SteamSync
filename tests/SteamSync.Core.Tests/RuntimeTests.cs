using Avalonia;
using SteamSync.Core.Logging;
using SteamSync.UI;
using SteamSync.UI.Views;

namespace SteamSync.Core.Tests;

public sealed class RuntimeTests
{
    [Fact]
    public async Task ThemeAndViewsLoadWithoutDesktopLifetime()
    {
        // A separate STA initializes compiled XAML without a desktop session, app data or Steam.
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().SetupWithoutStarting();
                Assert.Null(Application.Current!.ApplicationLifetime);
                Assert.NotEmpty(Application.Current.Styles);
                var window = new MainWindow();
                Assert.Null(window.DataContext);
                Assert.NotNull(new GameListView().Content);
                Assert.NotNull(new SettingsView().Content);
                window.Close();
                finished.SetResult();
            }
            catch (Exception ex) { finished.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task ClearAndAddUseTheSameOrderedDispatcher()
    {
        var pending = new Queue<Action>();
        await using var logger = new SyncLogger(false, pending.Enqueue);
        logger.Log("visible");
        pending.Dequeue()();
        await Task.Run(() =>
        {
            logger.Log("queued");
            logger.Clear();
            logger.Log("after");
        });
        Assert.EndsWith("visible", Assert.Single(logger.LogLines));
        while (pending.TryDequeue(out var update)) update();
        Assert.EndsWith("after", Assert.Single(logger.LogLines));
        Assert.Equal(logger.FullLogText, logger.LogLines[0]);
    }

    [Fact]
    public async Task WriterDrainsInMemoryOrderWithoutBlockingProducers()
    {
        using var release = new ManualResetEventSlim();
        using var output = new StringWriter();
        var logger = new SyncLogger(null, () =>
        {
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new IOException("Producer blocked");
            return output;
        });
        try
        {
            await Task.Run(() => Parallel.For(0, 400, i => logger.Log($"event {i}")));
            Assert.Equal(300, logger.LogLines.Count);
        }
        finally
        {
            release.Set();
            await logger.DisposeAsync();
        }
        Assert.Equal(logger.FullLogText + Environment.NewLine, output.ToString());
    }

    [Fact]
    public async Task UnavailableLogFileKeepsMemoryLoggingUsable()
    {
        var logger = new SyncLogger(null, () => throw new UnauthorizedAccessException("fixture"));
        logger.Log("preserved");
        await logger.DisposeAsync();
        Assert.Contains("File logging unavailable", logger.FullLogText);
        Assert.Contains("preserved", logger.FullLogText);
    }
}
