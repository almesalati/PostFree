using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Styling;
using PostFree.Core.Model;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// View lookup: a view-model shown as content (dock panes, documents, dialogs' content) gets its view from this one template,
/// registered on <c>Application.DataTemplates</c>. Other types fall through to the next template (by default their ToString).
/// </summary>
public sealed class ViewMap : IDataTemplate
{
    /// <summary>
    /// View-model type → view (null: no view for that case, the fallback shows); the most derived registered type wins.
    /// SidebarView, WelcomeView and CommandPalette take MainViewModel / its Palette and are hosted directly (DockShell, MainWindow).
    /// </summary>
    static readonly Dictionary<Type, Func<object, Control?>> Views = new()
    {
        // One tab view-model, a view per kind, as WPF's TabTemplateSelector.
        [typeof(RequestTabViewModel)] = vm => ((RequestTabViewModel)vm).Kind switch
        {
            RequestKind.WebSocket => new WebSocketView(),
            RequestKind.Grpc => new GrpcView(),
            RequestKind.SocketIo => new SocketIoView(),
            RequestKind.Mqtt => new MqttView(),
            _ => new RequestView(),
        },
        [typeof(FolderTabViewModel)] = _ => new FolderView(),
        [typeof(EnvironmentsTabViewModel)] = _ => new EnvironmentsView(),
        [typeof(WorkspaceHomeViewModel)] = _ => new WorkspaceHomeView(),
        [typeof(InfraTabViewModel)] = InfraViews.Create,
        [typeof(NetworkOverviewTabViewModel)] = _ => new NetworkOverviewView(),
        [typeof(NetworkTroubleshootTabViewModel)] = _ => new NetworkTroubleshootView(),
        [typeof(NetworkDevicesTabViewModel)] = _ => new NetworkDevicesView(),
        [typeof(NetworkVlansTabViewModel)] = _ => new NetworkVlansView(),
        [typeof(NetworkDnsTabViewModel)] = _ => new NetworkDnsView(),
        [typeof(NetworkHostTabViewModel)] = _ => new NetworkHostView(),
        [typeof(NetworkHomeTabViewModel)] = _ => new NetworkHomeView(),
        [typeof(NetworkMonitorTabViewModel)] = _ => new NetworkMonitorView(),
        [typeof(NetworkTrafficTabViewModel)] = _ => new NetworkTrafficView(),
        [typeof(ToolsTabViewModel)] = vm => new ToolsView { DataContext = ((ToolsTabViewModel)vm).Tools },
        [typeof(AssistantTabViewModel)] = vm => new AssistantView { DataContext = ((AssistantTabViewModel)vm).Assistant },
        [typeof(UnsavedChangesViewModel)] = _ => new UnsavedChangesView(),
        [typeof(SqlQueryTabViewModel)] = _ => new SqlQueryView(),
        [typeof(TableDataTabViewModel)] = _ => new TableDataView(),
        [typeof(DbObjectTabViewModel)] = _ => new DbObjectView(),
        [typeof(DbDashboardTabViewModel)] = _ => new DbDashboardView(),
        [typeof(ErdTabViewModel)] = _ => new ErdView(),
        [typeof(BrokerTabViewModel)] = _ => new BrokerView(),
        [typeof(ScriptFileTabViewModel)] = _ => new ScriptFileView(),
        [typeof(BrokerObjectTabViewModel)] = _ => new BrokerObjectView(),
        [typeof(TerminalTabViewModel)] = _ => new TerminalTabView(),
        [typeof(RdpTabViewModel)] = _ => new RdpView(),
        [typeof(VncTabViewModel)] = _ => new VncTabView(),
        [typeof(PlaybookTabViewModel)] = _ => new PlaybookView(),
        [typeof(InventoryTabViewModel)] = _ => new InventoryView(),
        [typeof(RoleTabViewModel)] = _ => new RoleView(),
        [typeof(AnsibleRunTabViewModel)] = _ => new AnsibleRunView(),
        [typeof(ServerTabViewModel)] = _ => new ServerView(),
        [typeof(RemoteLogsTabViewModel)] = _ => new RemoteLogsView(),
        [typeof(SftpTabViewModel)] = _ => new SftpView(),
        [typeof(RemoteFileTabViewModel)] = _ => new RemoteFileView(),
        [typeof(BroadcastTabViewModel)] = _ => new BroadcastView(),
        [typeof(HostsTableTabViewModel)] = _ => new HostsTableView(),
        [typeof(PveGuestTabViewModel)] = _ => new PveGuestView(),
        [typeof(PveNodeTabViewModel)] = _ => new PveNodeView(),
        [typeof(PveClusterTabViewModel)] = _ => new PveClusterView(),
        [typeof(PbsTabViewModel)] = _ => new PbsView(),
        [typeof(PveTopologyTabViewModel)] = _ => new PveTopologyTabView(),
        [typeof(PveCloudProfileTabViewModel)] = _ => new PveCloudProfileView(),
        [typeof(PluginDocumentTabViewModel)] = vm => new PluginViewHost((PluginDocumentTabViewModel)vm),
    };

    /// <summary>Only view-models with a view: other view-model types (combo box choices, menu entries) keep their ToString.</summary>
    public bool Match(object? data)
    {
        for (var type = data?.GetType(); type is not null; type = type.BaseType)
            if (Views.ContainsKey(type)) return true;
        return false;
    }

    public Control? Build(object? param) => Create(param);

    public static Control Create(object? param)
    {
        for (var type = param?.GetType(); type is not null; type = type.BaseType)
            if (Views.TryGetValue(type, out var create) && create(param!) is { } view) return view;
        var fallback = new TextBlock
        {
            Text = $"{param?.GetType().Name} (view not ported yet)",
            Theme = AppThemes.Get("HintTextTheme"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        fallback.Bind(Layoutable.MarginProperty, fallback.GetResourceObservable("Space12"));
        return fallback;
    }
}

/// <summary>A control theme of Themes/Controls.axaml or Themes/Shell.axaml, for controls built in code.</summary>
public static class AppThemes
{
    public static ControlTheme Get(string key) => (ControlTheme)Application.Current!.FindResource(key)!;
}
