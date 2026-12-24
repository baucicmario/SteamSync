using Avalonia.Controls;
using Avalonia.Interactivity;
using SteamSync.UI.ViewModels;

namespace SteamSync.UI.Views;

public partial class SteamGridDbSetupWindow : Window
{
    public SteamGridDbSetupWindow() => InitializeComponent();

    private void Dismiss(object? sender, RoutedEventArgs args) => Close();

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (DataContext is SteamGridDbSetupViewModel setup)
            setup.ValidateAndSaveCommand.Cancel();
        base.OnClosing(e);
    }
}
