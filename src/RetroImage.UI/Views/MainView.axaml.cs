using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using RetroImage.UI.ViewModels;

namespace RetroImage.UI.Views;

public partial class MainView : UserControl
{
    public MainView()
    {
        InitializeComponent();
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        FileGrid.SelectionChanged += OnFileSelectionChanged;
        FileGrid.DoubleTapped += OnFileDoubleTapped;
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (ViewModel is { } vm) vm.Storage = TopLevel.GetTopLevel(this)?.StorageProvider;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (ViewModel is { } vm && TopLevel.GetTopLevel(this) is { } top) vm.Storage = top.StorageProvider;
    }

    private void OnFileSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ViewModel is not { } vm) return;
        vm.Browser.SelectedItems.Clear();
        vm.Browser.SelectedItems.AddRange(FileGrid.SelectedItems.OfType<FileItemViewModel>());
    }

    private async void OnFileDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel is { } vm && FileGrid.SelectedItem is FileItemViewModel item)
            await vm.Browser.OpenItemAsync(item);
    }

    private static void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (ViewModel is not { } vm || vm.Dialog is not null) return;
        var files = e.DataTransfer.TryGetFiles()?.ToList();
        if (files is { Count: > 0 }) await vm.Browser.HandleDropAsync(files);
    }
}
