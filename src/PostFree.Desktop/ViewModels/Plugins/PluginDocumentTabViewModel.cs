using PostFree.Core.Plugins;
using PostFree.Plugins;

namespace PostFree.Desktop.ViewModels;

/// <summary>A document tab showing a plugin's view. Restored from the session even when its plugin is gone: the tab then explains why it is empty,
/// and comes back to life if the plugin is enabled again. Nothing of the plugin runs until the tab is shown.</summary>
public sealed class PluginDocumentTabViewModel : TabViewModel, IKeepsPluginView
{
    public PluginDocumentTabViewModel(WorkspaceViewModel owner, string pluginId, string documentId, string title, string? icon, string? argument) : base(owner)
    {
        (PluginId, DocumentId, Icon, Argument) = (pluginId, documentId, icon, argument);
        Title = title;
    }

    public string PluginId { get; }
    public string DocumentId { get; }
    public string? Icon { get; }
    /// <summary>Handed to the view factory; kept in the session.</summary>
    public string? Argument { get; }

    /// <summary>The plugin's view once built. The factory runs once per tab, so the view keeps its state when the shell drops and rebuilds the tab's chrome.</summary>
    public object? View { get; set; }

    public Func<object>? FactoryFrom(PluginActivation activation) =>
        activation.Documents.TryGetValue(DocumentId, out var create) ? () => create(new PluginDocumentRequest { Argument = Argument }) : null;

    public override void OnClosed()
    {
        View = null;
        base.OnClosed();
    }

    protected override bool IsModelProperty(string? name) => false;
    protected override object SnapshotModel() => Title;
    protected override void SaveCore() { }
    protected override void Fill(object source) { }
    protected override object ParseDraft(string json) => throw new NotSupportedException();
}

public sealed partial class WorkspaceViewModel
{
    /// <summary>Opens a plugin's document, or selects the tab already showing it with this argument.</summary>
    public PluginDocumentTabViewModel OpenPluginDocument(string pluginId, string documentId, string title, string? icon, string? argument)
    {
        var tab = Tabs.OfType<PluginDocumentTabViewModel>().FirstOrDefault(t => t.PluginId == pluginId && t.DocumentId == documentId && t.Argument == argument);
        if (tab is null) Tabs.Add(tab = new PluginDocumentTabViewModel(this, pluginId, documentId, title, icon, argument));
        SelectedTab = tab;
        SessionChanged();
        return tab;
    }
}
