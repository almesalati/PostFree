namespace PostFree.Desktop.ViewModels;

public sealed partial class WorkspaceViewModel
{
    /// <summary>A network tab (Tools > Network): one of each per workspace; opening it again focuses it.</summary>
    public T OpenNetwork<T>(Func<WorkspaceViewModel, T> create) where T : NetworkTabViewModel
    {
        var tab = Tabs.OfType<T>().FirstOrDefault();
        if (tab is null) Tabs.Add(tab = create(this));
        SelectedTab = tab;
        return tab;
    }
}
