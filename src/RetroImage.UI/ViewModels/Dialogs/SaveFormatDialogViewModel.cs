using CommunityToolkit.Mvvm.ComponentModel;
using RetroImage.UI.Models;

namespace RetroImage.UI.ViewModels.Dialogs;

public sealed partial class SaveFormatOption(SaveFormat format, bool selected) : ObservableObject
{
    public SaveFormat Format { get; } = format;
    public string Name => Format.Name;
    public string Description => Format.Description;

    [ObservableProperty]
    private bool _isSelected = selected;
}

/// <summary>"Save as / convert": picks the output format before the file dialog.</summary>
public sealed class SaveFormatDialogViewModel : DialogViewModel
{
    public SaveFormatDialogViewModel(IReadOnlyList<SaveFormat> formats, string sourceDescription)
    {
        Options = formats.Select((f, i) => new SaveFormatOption(f, i == 0)).ToList();
        SourceDescription = sourceDescription;
    }

    public override string Title => "Save as / convert";
    public override string AcceptText => "Continue…";

    public string SourceDescription { get; }
    public IReadOnlyList<SaveFormatOption> Options { get; }

    public SaveFormat Selected => (Options.FirstOrDefault(o => o.IsSelected) ?? Options[0]).Format;
}
