using System.Collections.Specialized;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Tree and Preview body views. Both are built on first use, off the UI thread: the tree parses the body once into a
/// <see cref="JsonDocument"/> and creates nodes only for the levels that get expanded. The view is a virtualized list of the
/// visible rows (<see cref="JsonTree.Rows"/>): a hierarchical TreeView re-walks every sibling to scroll, which stalls on 80k-item arrays.
/// </summary>
public sealed partial class ResponseViewModel
{
    bool _treeStarted, _previewStarted;

    /// <summary>The tree, once built. Reading it (the Tree view binds it) starts the build.</summary>
    public JsonTree? Tree
    {
        get
        {
            if (!_treeStarted) _ = BuildTreeAsync();
            return field;
        }
        private set => SetProperty(ref field, value);
    }

    [ObservableProperty] public partial string TreeStatus { get; private set; } = "";

    async Task BuildTreeAsync()
    {
        _treeStarted = true;
        if (Data is not { } data) return;
        TreeStatus = "Building tree…";
        var t = Perf.Now;
        try
        {
            Tree = await Task.Run(() =>
            {
                // NOTE: the document is never disposed; its pooled buffer goes back to the GC with this response.
                var doc = JsonDocument.Parse(data.Body, new JsonDocumentOptions { AllowTrailingCommas = true });
                return new JsonTree(doc.RootElement);
            });
            TreeStatus = "";
            _ = Perf.Rendered("tree built → rendered", t);
        }
        catch (JsonException ex)
        {
            TreeStatus = "Not JSON: " + ex.Message.Split(" Path:")[0].Split(" LineNumber:")[0];
        }
    }

    /// <summary>Decoded image for the Preview view (image/* responses).</summary>
    public BitmapSource? PreviewImage
    {
        get
        {
            if (!_previewStarted) _ = BuildPreviewAsync();
            return field;
        }
        private set => SetProperty(ref field, value);
    }

    // NOTE: HTML isn't rendered: WebBrowser is IE-based and WebView2 would be a new heavy dependency. Pretty shows the markup.
    [ObservableProperty] public partial string PreviewMessage { get; private set; } = "";

    async Task BuildPreviewAsync()
    {
        _previewStarted = true;
        if (Data is not { } data) return;
        if (!IsImage)
        {
            PreviewMessage = IsHtml ? "HTML preview isn't available. The markup is in Pretty." : "No preview for this content type.";
            return;
        }
        try
        {
            PreviewImage = await Task.Run(() =>
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = new MemoryStream(data.Body);
                image.EndInit();
                image.Freeze();
                return image;
            });
            PreviewMessage = $"{PreviewImage.PixelWidth} × {PreviewImage.PixelHeight}";
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or IOException or ArgumentException)
        {
            PreviewMessage = "Can't decode this image: " + ex.Message;
        }
    }

    /// <summary>
    /// JSONPath of the value at <paramref name="offset"/> in pretty JSON (the Pretty view's caret), e.g. <c>$.items[2].name</c>.
    /// A small scanner over brackets, keys and commas; it trusts the text to be well-formed.
    /// </summary>
    public static string JsonPathAt(string text, int offset)
    {
        // Per open container: the key (objects) or index (arrays) of the current member.
        var stack = new List<(bool IsArray, string? Key, int Index)>();
        string? lastString = null;
        var end = Math.Min(offset, text.Length);
        for (var i = 0; i < end; i++)
        {
            var c = text[i];
            switch (c)
            {
                case '"':
                    var start = ++i;
                    while (i < text.Length && text[i] != '"') i += text[i] == '\\' ? 2 : 1;
                    lastString = text[start..Math.Min(i, text.Length)];
                    break;
                case '{': stack.Add((false, null, 0)); break;
                case '[': stack.Add((true, null, 0)); break;
                case '}' or ']': if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); break;
                case ':' when stack.Count > 0 && !stack[^1].IsArray: stack[^1] = (false, lastString, 0); break;
                case ',' when stack.Count > 0: stack[^1] = stack[^1].IsArray ? (true, null, stack[^1].Index + 1) : (false, null, 0); break;
            }
        }
        var sb = new StringBuilder("$");
        foreach (var (isArray, key, index) in stack)
        {
            if (isArray) sb.Append('[').Append(index).Append(']');
            else if (key is not null) JsonTreeNode.AppendKey(sb, key);
            else break;
        }
        return sb.ToString();
    }
}

/// <summary>The visible rows of a JSON tree: the root, then each expanded node's children, depth first.</summary>
public sealed class JsonTree
{
    public JsonTree(JsonElement root)
    {
        Root = new JsonTreeNode(this, root, null, "$", -1);
        Root.ExpandQuietly();
        Rows.Add(Root);
        Rows.AddRange(Root.VisibleDescendants());
    }

    public JsonTreeNode Root { get; }
    public JsonTreeRows Rows { get; } = [];

    /// <summary>Replaces the rows under <paramref name="node"/> after it was expanded or collapsed (one reset for the list).</summary>
    internal void Refresh(JsonTreeNode node)
    {
        var i = Rows.IndexOf(node);
        if (i < 0) return; // under a collapsed ancestor: nothing visible changes
        var end = i + 1;
        while (end < Rows.Count && Rows[end].Depth > node.Depth) end++;
        Rows.RemoveRange(i + 1, end - i - 1);
        Rows.InsertRange(i + 1, node.VisibleDescendants());
        Rows.Reset();
    }
}

/// <summary>
/// Row list with a single Reset per change: ObservableCollection would raise one event per row (80k on expanding a big array),
/// and WPF collection views reject range events.
/// </summary>
public sealed class JsonTreeRows : List<JsonTreeNode>, INotifyCollectionChanged
{
    public event NotifyCollectionChangedEventHandler? CollectionChanged;
    internal void Reset() => CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
}

/// <summary>A JSON tree row over a <see cref="JsonElement"/>; children are created when the node is first expanded.</summary>
public sealed partial class JsonTreeNode : ObservableObject
{
    /// <summary>Over this many children, expanding builds them off the UI thread.</summary>
    const int AsyncChildren = 5_000;
    const int MaxPreview = 200;
    const double IndentStep = 16;

    readonly JsonTree _tree;
    readonly JsonElement _value;
    readonly string? _name;
    readonly int _index;
    JsonTreeNode[]? _children;
    bool _quiet;

    internal JsonTreeNode(JsonTree tree, JsonElement value, JsonTreeNode? parent, string? name, int index)
    {
        _tree = tree;
        _value = value;
        Parent = parent;
        Depth = parent is null ? 0 : parent.Depth + 1;
        _name = name;
        _index = index;
        ChildCount = value.ValueKind switch
        {
            JsonValueKind.Object => value.GetPropertyCount(),
            JsonValueKind.Array => value.GetArrayLength(),
            _ => 0,
        };
    }

    public JsonTreeNode? Parent { get; }
    public int Depth { get; }
    public Thickness Indent => new(Depth * IndentStep, 0, 0, 0);
    public string Key => _name ?? $"[{_index}]";
    public string Kind => _value.ValueKind switch
    {
        JsonValueKind.String => "string",
        JsonValueKind.Number => "number",
        JsonValueKind.True or JsonValueKind.False => "bool",
        JsonValueKind.Null => "null",
        JsonValueKind.Object => "object",
        JsonValueKind.Array => "array",
        _ => "",
    };
    public int ChildCount { get; }
    public bool HasChildren => ChildCount > 0;
    /// <summary>Scalars as JSON (strings shortened); containers as their size, e.g. "{3 keys}", "[80000 items]".</summary>
    public string Value => _value.ValueKind switch
    {
        JsonValueKind.String => Quote(_value.GetString() ?? ""),
        JsonValueKind.Object => ChildCount == 1 ? "{1 key}" : $"{{{ChildCount} keys}}",
        JsonValueKind.Array => ChildCount == 1 ? "[1 item]" : $"[{ChildCount} items]",
        _ => _value.GetRawText(),
    };

    public override string ToString() => $"{Key}: {Value}"; // the row's accessible name

    [ObservableProperty] public partial bool IsExpanded { get; set; }

    partial void OnIsExpandedChanged(bool value)
    {
        if (_quiet) return;
        if (!value || _children is not null) _tree.Refresh(this);
        else if (ChildCount > AsyncChildren) _ = LoadAndRefreshAsync();
        else { _children = Build(); _tree.Refresh(this); }
    }

    async Task LoadAndRefreshAsync()
    {
        var children = await Task.Run(Build);
        _children ??= children;
        if (IsExpanded) _tree.Refresh(this);
    }

    /// <summary>Expanded without touching the rows (initial build, Expand all): the caller refreshes once.</summary>
    internal void ExpandQuietly()
    {
        _children ??= Build();
        _quiet = true;
        IsExpanded = true;
        _quiet = false;
    }

    void CollapseQuietly()
    {
        _quiet = true;
        IsExpanded = false;
        _quiet = false;
    }

    JsonTreeNode[] Build()
    {
        var list = new JsonTreeNode[ChildCount];
        var i = 0;
        if (_value.ValueKind == JsonValueKind.Object)
            foreach (var p in _value.EnumerateObject()) list[i++] = new JsonTreeNode(_tree, p.Value, this, p.Name, -1);
        else
            foreach (var item in _value.EnumerateArray()) { list[i] = new JsonTreeNode(_tree, item, this, null, i); i++; }
        return list;
    }

    /// <summary>Rows under this node while it is expanded, depth first.</summary>
    internal List<JsonTreeNode> VisibleDescendants()
    {
        var rows = new List<JsonTreeNode>();
        Add(this);
        return rows;

        void Add(JsonTreeNode node)
        {
            if (!node.IsExpanded || node._children is null) return;
            foreach (var child in node._children)
            {
                rows.Add(child);
                Add(child);
            }
        }
    }

    /// <summary>Loaded child by key ("name" or "[3]"); null if not loaded.</summary>
    public JsonTreeNode? Child(string key) => _children?.FirstOrDefault(c => c.Key == key);

    /// <summary>Copy value: strings unquoted, everything else as JSON (containers indented).</summary>
    public string ValueText => _value.ValueKind switch
    {
        JsonValueKind.String => _value.GetString() ?? "",
        JsonValueKind.Object or JsonValueKind.Array => RequestTabViewModel.PrettyJson(_value.GetRawText()) ?? _value.GetRawText(),
        _ => _value.GetRawText(),
    };

    /// <summary>Exact RFC 9535 path, e.g. <c>$.items[3]['odd key']</c>.</summary>
    public string Path
    {
        get
        {
            var chain = new List<JsonTreeNode>();
            for (var n = this; n.Parent is not null; n = n.Parent) chain.Add(n);
            var sb = new StringBuilder("$");
            for (var i = chain.Count - 1; i >= 0; i--)
            {
                if (chain[i]._name is { } name) AppendKey(sb, name);
                else sb.Append('[').Append(chain[i]._index).Append(']');
            }
            return sb.ToString();
        }
    }

    internal static void AppendKey(StringBuilder sb, string key)
    {
        if (key.Length > 0 && (char.IsAsciiLetter(key[0]) || key[0] == '_') && key.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            sb.Append('.').Append(key);
        else
            sb.Append("['").Append(key.Replace("\\", "\\\\").Replace("'", "\\'")).Append("']");
    }

    /// <summary>Expands this node and its descendants, breadth first, creating at most <paramref name="budget"/> nodes.</summary>
    // NOTE: capped so "Expand all" on a 10 MB body can't create millions of rows; deeper levels stay collapsed.
    public void ExpandAll(int budget = 5_000)
    {
        var queue = new Queue<JsonTreeNode>([this]);
        while (queue.TryDequeue(out var node) && budget > 0)
        {
            if (node.ChildCount == 0) continue;
            if (node._children is null) budget -= node.ChildCount;
            node.ExpandQuietly();
            foreach (var child in node._children!) if (child.ChildCount > 0) queue.Enqueue(child);
        }
        _tree.Refresh(this);
    }

    /// <summary>Collapses this node and every expanded descendant.</summary>
    public void CollapseAll()
    {
        Collapse(this);
        _tree.Refresh(this);

        static void Collapse(JsonTreeNode node)
        {
            node.CollapseQuietly();
            if (node._children is null) return;
            foreach (var child in node._children) if (child.IsExpanded) Collapse(child);
        }
    }

    static string Quote(string s) => "\"" + (s.Length > MaxPreview ? s[..MaxPreview] + "…" : s).ReplaceLineEndings(" ") + "\"";
}
