using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace RetroImage.UI.ViewModels.Dialogs;

/// <summary>
/// Base for in-window modal dialogs. Dialogs render as an overlay inside the main
/// view, so the same code works on the desktop and in the browser (no extra windows).
/// </summary>
public abstract partial class DialogViewModel : ViewModelBase
{
    private readonly TaskCompletionSource<bool> _completion = new();

    public abstract string Title { get; }

    public virtual string AcceptText => "OK";
    public virtual string CancelText => "Cancel";
    public virtual bool ShowCancel => true;

    [ObservableProperty]
    private string? _error;

    public Task<bool> Result => _completion.Task;

    /// <summary>Validates input; return an error message to keep the dialog open.</summary>
    protected virtual string? Validate() => null;

    [RelayCommand]
    private void Accept()
    {
        Error = Validate();
        if (Error is null) _completion.TrySetResult(true);
    }

    [RelayCommand]
    private void Cancel() => _completion.TrySetResult(false);
}

public sealed class MessageDialogViewModel(string title, string message, bool isError = false) : DialogViewModel
{
    public override string Title { get; } = title;
    public string Message { get; } = message;
    public bool IsError { get; } = isError;
    public override bool ShowCancel => false;
}

public sealed class ConfirmDialogViewModel(string title, string message, string acceptText = "Yes", string cancelText = "No") : DialogViewModel
{
    public override string Title { get; } = title;
    public string Message { get; } = message;
    public override string AcceptText { get; } = acceptText;
    public override string CancelText { get; } = cancelText;
}

/// <summary>Single text input (rename, new folder, volume label).</summary>
public sealed partial class InputDialogViewModel(string title, string prompt, string initial, Func<string, string?>? validate = null) : DialogViewModel
{
    public override string Title { get; } = title;
    public string Prompt { get; } = prompt;

    [ObservableProperty]
    private string _text = initial;

    protected override string? Validate() => validate?.Invoke(Text);
}
