using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// The tab hosting a control and the variables in its scope: the WPF EditorSupport's VariableMenu.FindTab / Context / All.
/// </summary>
// NOTE: kept apart from VariableMenu (EditorSupport.cs) so the group ports stay in their own files. Fold these into
// VariableMenu, call them from VariableMenu.Build and drop the VariableMenu.Variables hook in one later change.
public static class TabVariables
{
    /// <summary>Points VariableMenu's "Insert variable" menus at the hosting tab. Called by the controls that build those menus.</summary>
    internal static void Install() => VariableMenu.Variables ??= c => FindTab(c) is { } tab ? All(tab) : null;

    /// <summary>The tab view-model in <paramref name="control"/>'s DataContext chain (visual parents, then logical ones for menus).</summary>
    public static TabViewModel? FindTab(StyledElement? control)
    {
        for (var e = control; e is not null; e = (e as Visual)?.GetVisualParent() as StyledElement ?? e.Parent)
            if (e.DataContext is TabViewModel tab) return tab;
        return null;
    }

    /// <summary>The variable context a tab resolves with (globals + active environment for non-item tabs).</summary>
    public static VariableContext Context(TabViewModel tab)
    {
        if (tab.Item is TreeItem item) return tab.Owner.CreateVariableContext(item);
        var ctx = new VariableContext();
        foreach (var kv in tab.Owner.Workspace.Info.Globals.Where(k => k.Enabled)) ctx.Globals[kv.Key] = kv.Value;
        if (tab.Owner.ActiveEnvironment is { } env)
        {
            foreach (var v in env.Variables.Where(v => v.Enabled)) ctx.Environment[v.Key] = v.Value;
            foreach (var (k, v) in tab.Owner.State.CurrentValues(env.Id)) ctx.Environment[k] = v;
        }
        return ctx;
    }

    public static List<VariableEntry> All(TabViewModel tab)
    {
        var ctx = Context(tab);
        var env = tab.Owner.ActiveEnvironment?.Name;
        return [.. ctx.Local.Keys.Concat(ctx.Data.Keys).Concat(ctx.Environment.Keys).Concat(ctx.Collection.Keys).Concat(ctx.Globals.Keys)
            .Distinct().Order(StringComparer.OrdinalIgnoreCase).Select(n => VariableMenu.Lookup(ctx, n, env)!)
            .Concat(VariableMenu.DynamicNames.Select(n => new VariableEntry(n, null, "Dynamic")))];
    }
}
