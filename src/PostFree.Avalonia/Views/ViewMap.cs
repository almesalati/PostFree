using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using PostFree.Core.Model;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// View lookup: a view-model shown as content (dock panes, documents, dialogs' content) gets its view from this one template,
/// registered on <c>Application.DataTemplates</c>. A view-model whose view isn't ported yet shows its type name.
/// </summary>
public sealed class ViewMap : IDataTemplate
{
    /// <summary>
    /// View-model type → view (null: not ported, the fallback shows); the most derived registered type wins.
    /// Planned entries (added as the views are ported): RequestTabViewModel (HTTP, GraphQL) → RequestView,
    /// FolderTabViewModel → FolderView, EnvironmentsTabViewModel → EnvironmentsView, SidebarViewModel → SidebarView,
    /// ResponseViewModel → ResponseView, UnsavedChangesViewModel → UnsavedChangesView. MainViewModel's start page
    /// (WelcomeView) and the palette (CommandPalette) are hosted by MainWindow directly, not looked up here.
    /// </summary>
    static readonly Dictionary<Type, Func<object, Control?>> Views = new()
    {
        // One tab view-model, a view per kind, as WPF's TabTemplateSelector.
        [typeof(RequestTabViewModel)] = vm => ((RequestTabViewModel)vm).Kind switch
        {
            RequestKind.WebSocket => new WebSocketView(),
            RequestKind.Grpc => new GrpcView(),
            _ => null,
        },
    };

    public bool Match(object? data) => data?.GetType().Namespace == typeof(MainViewModel).Namespace;

    public Control? Build(object? param)
    {
        for (var type = param?.GetType(); type is not null; type = type.BaseType)
            if (Views.TryGetValue(type, out var create) && create(param!) is { } view) return view;
        var fallback = new TextBlock
        {
            Text = $"{param?.GetType().Name} (view not ported yet)",
            Classes = { "hintText" },
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        fallback.Bind(Layoutable.MarginProperty, fallback.GetResourceObservable("Space12"));
        return fallback;
    }
}
