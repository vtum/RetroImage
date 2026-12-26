using Avalonia.Controls;
using RetroImage.UI.ViewModels;
using RetroImage.UI.ViewModels.Dialogs;

namespace RetroImage.UI.Views;

public partial class MainWindow : Window
{
    private bool _closeConfirmed;

    public MainWindow()
    {
        InitializeComponent();
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_closeConfirmed || DataContext is not MainViewModel { IsDirty: true } vm) return;

        e.Cancel = true;
        if (vm.Dialog is not null) return;
        bool discard = await vm.ShowDialogAsync(new ConfirmDialogViewModel(
            "Unsaved changes", $"{vm.Document!.FileName} has unsaved changes. Quit without saving?", "Quit", "Cancel"));
        if (!discard) return;
        _closeConfirmed = true;
        Close();
    }
}
