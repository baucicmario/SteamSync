using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using SteamSync.Core.Artwork;
using SteamSync.Core.Logging;
using SteamSync.Core.Models;
using SteamSync.UI;
using SteamSync.UI.ViewModels;
using SteamSync.UI.Views;

namespace SteamSync.Core.Tests;

public sealed class RuntimeTests
{
    private sealed class MatchWindow : FixMatchWindow
    {
        public void RaiseOpened() => OnOpened(EventArgs.Empty);
    }

    private sealed class SearchHandler : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent("""{"success":true,"data":[]}""") });
        }
    }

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
                var library = new GameListView();
                var headers = library.GetLogicalDescendants().OfType<Button>().ToList();
                var review = headers.Single(b => b.CommandParameter as string == "NeedsMatchReview");
                var installed = headers.Single(b => b.CommandParameter as string == "Installed");
                Assert.Equal(Grid.GetColumn(installed) - 1, Grid.GetColumn(review));
                var rows = library.FindControl<ListBox>("GameRows")!;
                var row = Assert.IsType<Grid>(rows.ItemTemplate!.Build(new DetectedGame { NeedsMatchReview = true }));
                var marker = row.Children.OfType<TextBlock>().Single(t => t.Text == "⚠");
                Assert.Equal(Grid.GetColumn(review), Grid.GetColumn(marker));
                Assert.Equal(((Grid)review.Parent!).ColumnDefinitions.ToString(), row.ColumnDefinitions.ToString());
                var prioritiseCheckbox = library.GetLogicalDescendants().OfType<CheckBox>()
                    .Single(c => c.Content as string == "Prioritise Launchers (Avoid Duplicates)");
                Assert.NotNull(prioritiseCheckbox);
                var settingsView = new SettingsView();
                Assert.NotNull(settingsView.Content);
                Assert.NotNull(settingsView.FindControl<ListBox>("LauncherPriorityList"));
                Assert.Single(settingsView.GetLogicalDescendants().OfType<CheckBox>(),
                    c => c.Content as string == "Sort uninstalled games at the bottom of Steam");
                Assert.Single(settingsView.GetLogicalDescendants().OfType<CheckBox>(),
                    c => c.Content as string == "Automatically check for updates");
                Assert.Single(settingsView.GetLogicalDescendants().OfType<Button>(),
                    b => b.Content as string == "Check for Updates");
                using var handler = new SearchHandler();
                var media = new MediaService("fixture", Path.GetTempPath(), new SyncLogger(false), handler);
                var vm = new FixMatchViewModel(new DetectedGame { Title = "Fixture" }, media);
                var match = new MatchWindow { DataContext = vm };
                Assert.NotNull(match.Content);
                Assert.Empty(handler.Paths);
                match.RaiseOpened();
                Assert.Equal("/api/v2/search/autocomplete/Fixture", Assert.Single(handler.Paths));
                match.Close();
                vm.DisposeAsync().AsTask().GetAwaiter().GetResult();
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
