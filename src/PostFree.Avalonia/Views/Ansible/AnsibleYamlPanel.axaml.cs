using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using PostFree.Core.Ansible;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>The YAML preview / editor and the problems list of an Ansible tab; clicking a problem shows its task.</summary>
public partial class AnsibleYamlPanel : UserControl
{
    public AnsibleYamlPanel()
    {
        YamlSyntax.Register();
        InitializeComponent();
        IssueList.AddHandler(PointerReleasedEvent, (_, _) => Reveal(), RoutingStrategies.Bubble, handledEventsToo: true);
        IssueList.AddHandler(KeyDownEvent, (_, e) => { if (e.Key == Key.Enter) Reveal(); }, RoutingStrategies.Tunnel);
    }

    void Reveal()
    {
        if (DataContext is AnsibleTabViewModel tab && IssueList.SelectedItem is AnsibleIssue issue) tab.RevealIssueCommand.Execute(issue);
    }
}
