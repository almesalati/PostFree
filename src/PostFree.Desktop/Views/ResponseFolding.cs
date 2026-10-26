using System.Windows;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Folding;

namespace PostFree.Desktop.Views;

/// <summary>
/// Code folding for read-only response editors: <c>views:ResponseFolding.Syntax="Json"</c> (or "XML"/"HTML").
/// Fold ranges are computed off the UI thread from a document snapshot; only installing them runs on it.
/// </summary>
public static class ResponseFolding
{
    /// <summary>More folds than this keeps the outermost ones: installing is linear in folds and runs on the UI thread.</summary>
    // NOTE: a ceiling for multi-MB pretty JSON; deeper levels just aren't foldable there.
    const int MaxFoldings = 20_000;

    public static readonly DependencyProperty SyntaxProperty = DependencyProperty.RegisterAttached(
        "Syntax", typeof(string), typeof(ResponseFolding), new PropertyMetadata(null, OnSyntaxChanged));

    static readonly DependencyProperty ManagerProperty = DependencyProperty.RegisterAttached(
        "Manager", typeof(FoldingManager), typeof(ResponseFolding));

    public static string? GetSyntax(DependencyObject d) => (string?)d.GetValue(SyntaxProperty);
    public static void SetSyntax(DependencyObject d, string? value) => d.SetValue(SyntaxProperty, value);

    static void OnSyntaxChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextEditor editor) return;
        if (e.OldValue is null) editor.DocumentChanged += (_, _) => _ = UpdateAsync(editor);
        _ = UpdateAsync(editor);
    }

    static async Task UpdateAsync(TextEditor editor)
    {
        if (editor.GetValue(ManagerProperty) is FoldingManager old)
        {
            FoldingManager.Uninstall(old);
            editor.ClearValue(ManagerProperty);
        }
        var syntax = GetSyntax(editor);
        if (editor.Document is not { } doc || syntax is not ("Json" or "XML" or "HTML")) return;
        var snapshot = doc.CreateSnapshot();
        var foldings = await Task.Run(() => syntax == "Json" ? JsonFoldings(snapshot.Text) : XmlFoldings(snapshot.Text));
        if (editor.Document != doc || GetSyntax(editor) != syntax || editor.GetValue(ManagerProperty) is not null) return;
        var t = Perf.Now;
        var manager = FoldingManager.Install(editor.TextArea);
        manager.UpdateFoldings(foldings, -1);
        editor.SetValue(ManagerProperty, manager);
        Perf.Log($"folding install, {foldings.Count} folds (UI)", t);
    }

    /// <summary>Multi-line { } and [ ] blocks, outside strings.</summary>
    internal static List<NewFolding> JsonFoldings(string text)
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
        var keep = found.Count > MaxFoldings ? found.OrderBy(f => f.Depth).Take(MaxFoldings) : found;
        return [.. keep.Select(f => f.Folding).OrderBy(f => f.StartOffset)];
    }

    static List<NewFolding> XmlFoldings(string text) =>
        [.. new XmlFoldingStrategy().CreateNewFoldings(new TextDocument(text), out _)];
}
