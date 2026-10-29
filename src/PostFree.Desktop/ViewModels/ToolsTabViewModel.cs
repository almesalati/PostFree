namespace PostFree.Desktop.ViewModels;

/// <summary>The Developer tools tab (one per workspace, <see cref="WorkspaceViewModel.OpenTools"/>): hosts a <see cref="ToolsViewModel"/>.
/// Nothing to save: favorites, recipes and recent inputs are app settings.</summary>
public sealed class ToolsTabViewModel : TabViewModel
{
    public ToolsTabViewModel(WorkspaceViewModel owner) : base(owner)
    {
        Title = "Developer tools";
        Tools = new ToolsViewModel(AppSettings.Current ?? new AppSettings());
    }

    public ToolsViewModel Tools { get; }

    public override void OnClosed()
    {
        Tools.OnClosed();
        base.OnClosed();
    }

    protected override bool IsModelProperty(string? name) => false;
    protected override object SnapshotModel() => Title;
    protected override void SaveCore() { }
    protected override void Fill(object source) { }
    protected override object ParseDraft(string json) => throw new NotSupportedException();
}
