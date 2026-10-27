using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;

namespace PostFree.Desktop.Views;

/// <summary>What a drawn row list (<see cref="DiffLines"/>, <see cref="ChangedFileList"/>) tells its automation peer.</summary>
public interface IDrawnRows
{
    /// <summary>First and last row index in the viewport; (0, -1) when there is none.</summary>
    (int First, int Last) VisibleRows();
    string RowName(int index);
    /// <summary>The row's box in the list's coordinates.</summary>
    Rect RowBounds(int index);
    /// <summary>The selected (keyboard current) row, or -1.</summary>
    int SelectedRow { get; }
    /// <summary>Makes the row the selected one and scrolls it into view.</summary>
    void SelectRow(int index);
    /// <summary>A row that is a real control (merge hunk bar), else null.</summary>
    Control? RowControl(int index);
}

/// <summary>
/// The automation peer of a drawn row list: a List whose items are the rows in view (virtualized like the paint), each a ListItem with
/// a name, selection (one at a time) and keyboard focus (the list's focus on its selected row). The list creates it only when an
/// automation client asks, then reports scrolls, item changes and selection changes through <see cref="RowsChanged"/> and
/// <see cref="SelectionChanged"/>.
/// </summary>
public sealed class DrawnRowsPeer(Control owner, IDrawnRows rows) : ControlAutomationPeer(owner), ISelectionProvider
{
    readonly Dictionary<int, RowPeer> _peers = [];

    internal IDrawnRows Rows => rows;

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.List;

    protected override IReadOnlyList<AutomationPeer> GetChildrenCore()
    {
        var (first, last) = rows.VisibleRows();
        foreach (var index in _peers.Keys.Where(i => i < first || i > last).ToList()) _peers.Remove(index);
        var children = new List<AutomationPeer>(Math.Max(0, last - first + 1));
        for (var i = first; i <= last; i++)
            children.Add(rows.RowControl(i) is { } control ? CreatePeerForElement(control) : Row(i));
        return children;
    }

    RowPeer Row(int index)
    {
        if (!_peers.TryGetValue(index, out var peer)) _peers[index] = peer = new RowPeer(this, index);
        return peer;
    }

    /// <summary>Rows scrolled into or out of view, or (<paramref name="reset"/>) the rows themselves changed.</summary>
    public void RowsChanged(bool reset)
    {
        if (reset) _peers.Clear();
        InvalidateChildren();
    }

    public void SelectionChanged(int old, int @new)
    {
        if (_peers.TryGetValue(old, out var was)) was.RaisePropertyChangedEvent(SelectionItemPatternIdentifiers.IsSelectedProperty, true, false);
        if (_peers.TryGetValue(@new, out var now)) now.RaisePropertyChangedEvent(SelectionItemPatternIdentifiers.IsSelectedProperty, false, true);
        RaisePropertyChangedEvent(SelectionPatternIdentifiers.SelectionProperty, null, null);
    }

    bool ISelectionProvider.CanSelectMultiple => false;
    bool ISelectionProvider.IsSelectionRequired => false;

    IReadOnlyList<AutomationPeer> ISelectionProvider.GetSelection() =>
        rows.SelectedRow is var i and >= 0 && rows.RowControl(i) is null ? [Row(i)] : [];

    /// <summary>One drawn row.</summary>
    sealed class RowPeer(DrawnRowsPeer list, int index) : UnrealizedElementAutomationPeer, ISelectionItemProvider
    {
        Control Owner => list.Owner;

        protected override string? GetAcceleratorKeyCore() => null;
        protected override string? GetAccessKeyCore() => null;
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;
        protected override string? GetAutomationIdCore() => null;
        protected override string GetClassNameCore() => "DrawnRow";
        protected override AutomationPeer? GetLabeledByCore() => null;
        protected override string GetNameCore() => list.Rows.RowName(index);
        protected override AutomationPeer GetParentCore() => list;
        protected override bool IsContentElementCore() => true;
        protected override bool IsControlElementCore() => true;
        protected override bool IsEnabledCore() => Owner.IsEffectivelyEnabled;
        protected override bool IsKeyboardFocusableCore() => Owner.Focusable;
        protected override bool HasKeyboardFocusCore() => Owner.IsFocused && list.Rows.SelectedRow == index;

        protected override void SetFocusCore()
        {
            list.Rows.SelectRow(index);
            Owner.Focus();
        }

        protected override Rect GetBoundingRectangleCore() =>
            TopLevel.GetTopLevel(Owner) is { } root && Owner.TransformToVisual(root) is { } transform
                ? list.Rows.RowBounds(index).TransformToAABB(transform)
                : default;

        public bool IsSelected => list.Rows.SelectedRow == index;
        public ISelectionProvider SelectionContainer => list;
        public void Select() => list.Rows.SelectRow(index);
        public void AddToSelection() => Select();
        public void RemoveFromSelection() { } // single selection: there is always at most one, nothing to drop alone
    }
}
