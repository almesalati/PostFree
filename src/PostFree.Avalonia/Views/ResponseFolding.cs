using Avalonia;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Folding;

namespace PostFree.Desktop.Views;

/// <summary>
/// Code folding for editors: <c>views:ResponseFolding.Syntax="Json"</c> (or "XML"/"HTML"). Fold ranges are computed off the UI
/// thread from a document snapshot; only installing them runs on it. In an editable editor they follow the edits (debounced),
/// and collapsed blocks stay collapsed.
/// </summary>
public static class ResponseFolding
{
    /// <summary>More folds than this keeps the outermost ones: installing is linear in folds and runs on the UI thread. An
    /// editable editor re-applies them after every pause in typing, so it keeps fewer (~10 ms on the UI thread).</summary>
    // NOTE: a ceiling for multi-MB JSON; deeper levels just aren't foldable there.
    const int MaxFoldings = 20_000, MaxEditableFoldings = 5_000;
    static readonly TimeSpan EditDelay = TimeSpan.FromMilliseconds(400);

    public static readonly AttachedProperty<string?> SyntaxProperty =
        AvaloniaProperty.RegisterAttached<TextEditor, string?>("Syntax", typeof(ResponseFolding));

    static readonly AttachedProperty<FoldingManager?> ManagerProperty =
        AvaloniaProperty.RegisterAttached<TextEditor, FoldingManager?>("Manager", typeof(ResponseFolding));

    /// <summary>Bumped per change of the editor's document or text: a computation started before a newer one is dropped.</summary>
    static readonly AttachedProperty<int> VersionProperty =
        AvaloniaProperty.RegisterAttached<TextEditor, int>("Version", typeof(ResponseFolding));

    static ResponseFolding() => SyntaxProperty.Changed.AddClassHandler<TextEditor>((editor, e) =>
    {
        if (e.OldValue is null)
        {
            editor.DocumentChanged += (_, _) => _ = UpdateAsync(editor, reinstall: true, delay: false);
            editor.TextChanged += (_, _) => { if (!editor.IsReadOnly) _ = UpdateAsync(editor, reinstall: false, delay: true); };
        }
        _ = UpdateAsync(editor, reinstall: true, delay: false);
    });

    public static string? GetSyntax(TextEditor editor) => editor.GetValue(SyntaxProperty);
    public static void SetSyntax(TextEditor editor, string? value) => editor.SetValue(SyntaxProperty, value);

    static async Task UpdateAsync(TextEditor editor, bool reinstall, bool delay)
    {
        var version = editor.GetValue(VersionProperty) + 1;
        editor.SetValue(VersionProperty, version);
        if (reinstall && editor.GetValue(ManagerProperty) is { } old)
        {
            FoldingManager.Uninstall(old);
            editor.ClearValue(ManagerProperty);
        }
        if (delay) await Task.Delay(EditDelay);
        var syntax = GetSyntax(editor);
        if (editor.GetValue(VersionProperty) != version) return;
        if (editor.Document is not { } doc || syntax is not ("Json" or "XML" or "HTML"))
        {
            if (editor.GetValue(ManagerProperty) is { } stale) stale.Clear();
            return;
        }
        var snapshot = doc.CreateSnapshot();
        var max = editor.IsReadOnly ? MaxFoldings : MaxEditableFoldings;
        var foldings = await Task.Run(() => syntax == "Json" ? JsonFoldings(snapshot.Text, max) : XmlFoldings(snapshot.Text));
        if (editor.Document != doc || GetSyntax(editor) != syntax || editor.GetValue(VersionProperty) != version) return;
        var t = Perf.Now;
        var manager = editor.GetValue(ManagerProperty) ?? FoldingManager.Install(editor.TextArea);
        manager.UpdateFoldings(foldings, -1); // keeps the collapsed state of folds that are still there
        editor.SetValue(ManagerProperty, manager);
        Perf.Log($"folding update, {foldings.Count} folds (UI)", t);
    }

    /// <summary>Multi-line { } and [ ] blocks, outside strings.</summary>
    internal static List<NewFolding> JsonFoldings(string text, int max = MaxFoldings)
    {
        var found = new List<(NewFolding Folding, int Depth)>();
        var open = new Stack<(int Offset, int Line, char Kind)>();
        var line = 0;
        for (var i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '\n': line++; break;
                case '"':
                    for (i++; i < text.Length && text[i] != '"'; i++)
                        if (text[i] == '\\') i++;
                        else if (text[i] == '\n') line++;
                    break;
                case '{' or '[': open.Push((i, line, text[i])); break;
                case '}' or ']' when open.Count > 0:
                    var (start, startLine, kind) = open.Pop();
                    if (line > startLine) found.Add((new NewFolding(start, i + 1) { Name = kind == '{' ? "{…}" : "[…]" }, open.Count));
                    break;
            }
        }
        var keep = found.Count > max ? found.OrderBy(f => f.Depth).Take(max) : found;
        return [.. keep.Select(f => f.Folding).OrderBy(f => f.StartOffset)];
    }

    static List<NewFolding> XmlFoldings(string text) =>
        [.. new XmlFoldingStrategy().CreateNewFoldings(new TextDocument(text), out _)];
}
