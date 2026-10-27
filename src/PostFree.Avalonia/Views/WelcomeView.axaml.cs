using System.Globalization;
using Avalonia.Controls;
using Avalonia.Data.Converters;

namespace PostFree.Desktop.Views;

public partial class WelcomeView : UserControl
{
    public WelcomeView() => InitializeComponent();

    /// <summary>Workspace path → its folder name (card title).</summary>
    public static IValueConverter FolderName { get; } = new FuncValueConverter<string?, string>(path =>
        path is null ? "" : Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
}
