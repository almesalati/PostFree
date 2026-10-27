namespace PostFree.Desktop.Views;

/// <summary>Side-by-side read-only JSON: the tab's unsaved edits vs. the saved (remote) version. DataContext: a <see cref="ViewModels.JsonCompare"/>.</summary>
public partial class JsonCompareWindow : ToolWindow
{
    public JsonCompareWindow() => InitializeComponent();
}
