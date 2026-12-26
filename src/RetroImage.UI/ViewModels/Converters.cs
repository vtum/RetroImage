using Avalonia.Data.Converters;
using Avalonia.Media;

namespace RetroImage.UI.ViewModels;

public static class Converters
{
    /// <summary>Folders are shown in bold in the file list.</summary>
    public static readonly IValueConverter BoldIfTrue =
        new FuncValueConverter<bool, FontWeight>(b => b ? FontWeight.SemiBold : FontWeight.Normal);
}
