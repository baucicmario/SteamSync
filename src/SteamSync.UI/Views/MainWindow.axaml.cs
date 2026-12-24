using Avalonia.Controls;

namespace SteamSync.UI.Views;

public partial class MainWindow : Window
{
    private bool _opened;

    protected override async void OnOpened(System.EventArgs e)
    {
        base.OnOpened(e);
        if (_opened || DataContext is not ViewModels.MainViewModel vm) return;
        _opened = true;
        if (vm.Settings.CreateSetup() is { } setup)
        {
            var window = new SteamGridDbSetupWindow { DataContext = setup };
            await window.ShowDialog(this);
            vm.Settings.FinishSetup();
        }
        vm.StartAutomation();
    }

    public MainWindow()
    {
        InitializeComponent();
    }
}
