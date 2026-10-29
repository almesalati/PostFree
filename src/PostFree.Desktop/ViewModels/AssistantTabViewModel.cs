namespace PostFree.Desktop.ViewModels;

/// <summary>The Assistant tab (one per workspace, <see cref="WorkspaceViewModel.OpenAssistant"/>): hosts the app's
/// <see cref="AssistantViewModel"/>, so the conversation outlives the tab and a workspace switch.</summary>
public sealed class AssistantTabViewModel : TabViewModel
{
    public AssistantTabViewModel(WorkspaceViewModel owner, AssistantViewModel assistant) : base(owner)
    {
        Title = "Assistant";
        Assistant = assistant;
    }

    public AssistantViewModel Assistant { get; }

    protected override bool IsModelProperty(string? name) => false;
    protected override object SnapshotModel() => Title;
    protected override void SaveCore() { }
    protected override void Fill(object source) { }
    protected override object ParseDraft(string json) => throw new NotSupportedException();
}
