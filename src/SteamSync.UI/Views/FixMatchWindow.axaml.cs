using Avalonia.Controls;
using SteamSync.UI.ViewModels;

namespace SteamSync.UI.Views;

public partial class FixMatchWindow : Window
{
    public FixMatchWindow()
    {
        InitializeComponent();
        Opened += async (_, _) =>
        {
            if (DataContext is FixMatchViewModel vm) await vm.OpenAsync();
        };
    }
}
