using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace SteamSync.UI.Views;

public partial class GameListView : UserControl
{
    public GameListView()
    {
        InitializeComponent();
    }

    private void ScrollToFirstGame(object? sender, RoutedEventArgs e)
    {
        // Wait for the sort command to replace the bound list before scrolling.
        Dispatcher.UIThread.Post(() => GameRows.ScrollIntoView(0), DispatcherPriority.Loaded);
    }
}
