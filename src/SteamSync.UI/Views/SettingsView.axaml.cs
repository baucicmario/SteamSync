using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using SteamSync.UI.ViewModels;

namespace SteamSync.UI.Views;

public partial class SettingsView : UserControl
{
    private const double DragThreshold = 6;
    private static readonly DataFormat<string> PriorityFormat =
        DataFormat.CreateStringApplicationFormat("steamsync.launcher-priority");

    private Point? _dragStart;
    private PointerPressedEventArgs? _dragPressArgs;
    private LauncherPriorityItem? _draggedItem;
    private bool _isDragging;

    public SettingsView()
    {
        InitializeComponent();
        LauncherPriorityList.AddHandler(PointerPressedEvent, OnPriorityPointerPressed, RoutingStrategies.Tunnel);
        LauncherPriorityList.AddHandler(PointerMovedEvent, OnPriorityPointerMoved, RoutingStrategies.Tunnel);
        LauncherPriorityList.AddHandler(PointerReleasedEvent, OnPriorityPointerReleased, RoutingStrategies.Tunnel);
        LauncherPriorityList.AddHandler(DragDrop.DragOverEvent, OnPriorityDragOver);
        LauncherPriorityList.AddHandler(DragDrop.DropEvent, OnPriorityDrop);
    }

    private void OnPriorityPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(LauncherPriorityList).Properties.IsLeftButtonPressed) return;
        if (e.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) != null)
        {
            ClearPendingDrag();
            return;
        }
        var row = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (row?.DataContext is not LauncherPriorityItem item) return;
        _dragStart = e.GetPosition(LauncherPriorityList);
        _dragPressArgs = e;
        _draggedItem = item;
    }

    private async void OnPriorityPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_isDragging || _dragStart is not Point start || _dragPressArgs is not PointerPressedEventArgs press ||
            _draggedItem is not LauncherPriorityItem item)
            return;
        if (!e.GetCurrentPoint(LauncherPriorityList).Properties.IsLeftButtonPressed)
        {
            ClearPendingDrag();
            return;
        }

        var current = e.GetPosition(LauncherPriorityList);
        if (Math.Abs(current.X - start.X) < DragThreshold && Math.Abs(current.Y - start.Y) < DragThreshold)
            return;

        _isDragging = true;
        _dragStart = null;
        _dragPressArgs = null;
        try
        {
            using var data = new DataTransfer();
            data.Add(DataTransferItem.Create(PriorityFormat, item.PlatformId));
            await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Move);
        }
        finally
        {
            _isDragging = false;
            _draggedItem = null;
        }
    }

    private void OnPriorityPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_isDragging) return;
        ClearPendingDrag();
    }

    private void ClearPendingDrag()
    {
        _dragStart = null;
        _dragPressArgs = null;
        _draggedItem = null;
    }

    private void OnPriorityDragOver(object? sender, DragEventArgs e)
    {
        bool valid = _draggedItem != null && e.DataTransfer.Contains(PriorityFormat);
        e.DragEffects = valid ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnPriorityDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not SettingsViewModel vm || _draggedItem is not LauncherPriorityItem dragged ||
            !e.DataTransfer.Contains(PriorityFormat))
            return;

        int targetIndex = ResolveTargetIndex(e, vm);
        vm.MoveLauncherPriority(dragged, targetIndex);
        e.Handled = true;
    }

    private int ResolveTargetIndex(DragEventArgs e, SettingsViewModel vm)
    {
        var row = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (row?.DataContext is LauncherPriorityItem target)
        {
            int index = vm.LauncherPriority.IndexOf(target);
            if (index >= 0) return index;
        }
        return vm.LauncherPriority.Count - 1;
    }
}
