using Avalonia.Controls;

namespace SteamSync.UI.Views;

public partial class MainWindow : Window
{
    private bool _closing;
    private bool _ready;

    protected override async void OnOpened(System.EventArgs e)
    {
        base.OnOpened(e);
        if (DataContext is not ViewModels.MainViewModel vm) return;
        if (vm.Settings.CreateSetup() is { } setup)
        {
            var window = new SteamGridDbSetupWindow { DataContext = setup };
            await window.ShowDialog(this);
            vm.Settings.FinishSetup();
        }
        if (!_closing) vm.StartAutomation();
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_ready || e.Cancel || DataContext is not ViewModels.MainViewModel vm) return;
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        await vm.ShutdownAsync();
        _ready = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(Close);
    }

    public MainWindow()
    {
        InitializeComponent();
    }
}
