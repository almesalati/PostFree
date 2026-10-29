using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>The workspaces home. Its cards are read again each time it is shown; Esc returns to the open workspace.</summary>
public partial class WelcomeView : UserControl
{
    public WelcomeView() => InitializeComponent();

    /// <summary>Workspace path → its folder name (card title).</summary>
    public static IValueConverter FolderName { get; } = new FuncValueConverter<string?, string>(path =>
        path is null ? "" : Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if ((change.Property == IsVisibleProperty && IsVisible || change.Property == DataContextProperty) && IsVisible && DataContext is MainViewModel main)
            _ = main.WorkspacesHome.RefreshAsync();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape && DataContext is MainViewModel { HasWorkspace: true } main)
        {
            main.CloseWorkspacesHomeCommand.Execute(null);
            e.Handled = true;
        }
    }
}
