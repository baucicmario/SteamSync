using System;
using Avalonia.Controls;
using Avalonia.Input;
using SteamSync.UI.ViewModels;

namespace SteamSync.UI.Views;

public partial class EditGameWindow : Window
{
    public EditGameWindow()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (DataContext is EditGameViewModel vm)
        {
            vm.RequestClose += OnRequestClose;
        }
    }

    private void OnRequestClose(bool result)
    {
        Close(result);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        if (e.Key == Key.Escape)
        {
            Close(false);
            e.Handled = true;
        }
    }
}
