using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Model;
using PostFree.Core.Text;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// A saved example response. The body lives in a <see cref="TextDocument"/> the editor edits in place (no copy of the text per
/// keystroke); a large body's document is built off the UI thread when first shown. JSON bodies get the response viewer's tools:
/// folding, a Tree view, a JSONPath filter and a validation bar, all computed off the UI thread from a snapshot.
/// </summary>
public sealed partial class ExampleViewModel : ObservableObject, IEditTracked
{
    /// <summary>The saved fields; the rest (document, views, checks) never marks the tab dirty.</summary>
    public bool IsEdit(string? propertyName) => propertyName is nameof(Name) or nameof(Status) or nameof(Body) or nameof(Headers);

    public const int BodyTab = 0, TreeTab = 1, HeadersTab = 2, SchemaTab = 3;

    /// <summary>Over this many characters the document is built, beautified and parsed on the pool.</summary>
    const int LargeBody = 256 * 1024;
    static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(300);

    string _body = "";
    TextDocument? _document;
    bool _documentStarted;
    int _version;

    public ExampleViewModel() => Headers.Changed += (_, _) =>
    {
        OnPropertyChanged(nameof(Headers));
        OnPropertyChanged(nameof(BodySyntax));
        OnPropertyChanged(nameof(IsJson));
        ScheduleChecks();
    };

    [ObservableProperty] public partial string Name { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    public partial int Status { get; set; } = 200;

    partial void OnStatusChanged(int value) => OnSchemasChanged(null, EventArgs.Empty);

    public TrackedCollection<KeyValueViewModel> Headers { get; } = [];

    // ---- Body ----

    /// <summary>The body text. Reading it copies the document's text: for saving, not per keystroke.</summary>
    public string Body
    {
        get => _document?.Text ?? _body;
        set
        {
            if (_document is { } doc) doc.Text = value; // TextChanged raises the notifications
            else if (_body != value)
            {
                _body = value;
                BodyChanged();
            }
        }
    }

    /// <summary>The editor's document, built on first read: at once for a small body, on the pool for a large one (null meanwhile).</summary>
    public TextDocument? BodyDocument
    {
        get
        {
            if (!_documentStarted) _ = BuildDocumentAsync();
            return _document;
        }
    }

    /// <summary>A large body's document is being built.</summary>
    [ObservableProperty] public partial bool IsLoading { get; private set; }

    async Task BuildDocumentAsync()
    {
        _documentStarted = true;
        var text = _body;
        if (text.Length <= LargeBody) Attach(new TextDocument(text));
        else
        {
            IsLoading = true;
            var ui = Thread.CurrentThread;
            var doc = await Task.Run(() => Owned(new TextDocument(text), ui));
            if (_body == text) Attach(doc); // else Body was set meanwhile: build again from it
            else _documentStarted = false;
            IsLoading = false;
        }
        OnPropertyChanged(nameof(BodyDocument));
        ScheduleChecks();
    }

    void Attach(TextDocument doc)
    {
        _document = doc;
        _body = "";
        doc.TextChanged += (_, _) => BodyChanged();
    }

    static TextDocument Owned(TextDocument doc, Thread ui)
    {
        if (ui != Thread.CurrentThread) doc.SetOwnerThread(ui);
        return doc;
    }

    int BodyLength => _document?.TextLength ?? _body.Length;

    void BodyChanged()
    {
        _version++;
        OnPropertyChanged(nameof(Body)); // the tab marks itself dirty; nothing reads the text here
        OnPropertyChanged(nameof(BodySize));
        if (Tree is not null && View != TreeTab) Tree = null; // rebuilt when the Tree view is shown again
        ScheduleChecks();
    }

    /// <summary>The body's text on the pool: a snapshot is taken here (cheap), its text built there.</summary>
    Func<string> TextSource()
    {
        if (_document is not { } doc) return () => _body;
        var snapshot = doc.CreateSnapshot();
        return () => snapshot.Text;
    }

    public string BodySize => BodyLength switch
    {
        0 => "Empty",
        < 1024 and var n => $"{n} chars",
        var n => $"{n / 1024.0:0.#} K chars",
    };

    /// <summary>Highlighting from the example's Content-Type header; JSON when there is none.</summary>
    public string BodySyntax
    {
        get
        {
            var type = Headers.FirstOrDefault(h => h.Enabled && h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))?.Value ?? "application/json";
            return type.Contains("json", StringComparison.OrdinalIgnoreCase) ? "Json"
                : type.Contains("html", StringComparison.OrdinalIgnoreCase) ? "HTML"
                : type.Contains("xml", StringComparison.OrdinalIgnoreCase) ? "XML"
                : type.Contains("javascript", StringComparison.OrdinalIgnoreCase) ? "JavaScript" : "";
        }
    }

    public bool IsJson => BodySyntax == "Json";

    /// <summary>Pretty-prints the body when it is JSON (on the pool for a large one).</summary>
    [RelayCommand] Task Beautify() => RewriteAsync(RequestTabViewModel.PrettyJson);

    [RelayCommand] Task Minify() => RewriteAsync(RequestTabViewModel.MinifyJson);

    async Task RewriteAsync(Func<string, string?> rewrite)
    {
        var version = _version;
        var source = TextSource();
        var result = BodyLength > LargeBody ? await Task.Run(() => rewrite(source())) : rewrite(source());
        // NOTE: replaced in place, so Ctrl+Z undoes it; for a multi-MB body the UI-thread replace is the remaining cost.
        if (result is not null && version == _version) Body = result;
    }

    // ---- Tree ----

    /// <summary>The example's tab: Body (editable text), Tree or Headers.</summary>
    [ObservableProperty] public partial int View { get; set; }

    partial void OnViewChanged(int value)
    {
        if (value == TreeTab && Tree is null) _ = BuildTreeAsync();
    }

    [ObservableProperty] public partial JsonTree? Tree { get; private set; }
    [ObservableProperty] public partial string TreeStatus { get; private set; } = "";

    async Task BuildTreeAsync()
    {
        var version = _version;
        var source = TextSource();
        TreeStatus = "Building tree…";
        try
        {
            var tree = await Task.Run(() =>
            {
                // NOTE: the document is never disposed; its pooled buffer goes back to the GC with the tree.
                var doc = JsonDocument.Parse(MaskVariables(source()), new JsonDocumentOptions { AllowTrailingCommas = true });
                return new JsonTree(doc.RootElement);
            });
            if (version != _version) return;
            (Tree, TreeStatus) = (tree, "");
        }
        catch (JsonException ex)
        {
            if (version == _version) TreeStatus = "Not JSON: " + ex.Message.Split(" Path:")[0].Split(" LineNumber:")[0];
        }
    }

    /// <summary>Unquoted placeholders (<c>"count": {{request.body.count}}</c>) parse as 0 in the tree, filter and validation.</summary>
    static string MaskVariables(string text) => RequestTabViewModel.MaskVariables(text);

    // ---- JSONPath filter ----

    [ObservableProperty] public partial string FilterText { get; set; } = "";
    [ObservableProperty] public partial string? FilterError { get; private set; }

    /// <summary>The filter result, read-only; null while no filter applies.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFiltered))]
    public partial TextDocument? FilterDocument { get; private set; }

    public bool IsFiltered => FilterDocument is not null;

    partial void OnFilterTextChanged(string value) => ScheduleChecks();

    /// <summary>Tree "Filter by this path".</summary>
    [RelayCommand] public void FilterBy(string path) => (View, FilterText) = (BodyTab, path);

    // ---- Schema ----

    TrackedCollection<ResponseSchemaViewModel>? _schemas;

    /// <summary>The request tab's response schemas (set when the example joins the tab).</summary>
    public TrackedCollection<ResponseSchemaViewModel>? Schemas
    {
        get => _schemas;
        set
        {
            if (_schemas is not null) _schemas.Changed -= OnSchemasChanged;
            _schemas = value;
            if (value is not null) value.Changed += OnSchemasChanged;
            OnSchemasChanged(null, EventArgs.Empty);
        }
    }

    void OnSchemasChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(Schema));
        OnPropertyChanged(nameof(StatusKey));
        ScheduleChecks();
    }

    /// <summary>The schema this example is checked against: for its status, else its class ("2XX"), else "default".</summary>
    public ResponseSchemaViewModel? Schema => ResponseSchema.For(_schemas, Status, s => s.Status);

    /// <summary>This example's own status as a schema key, e.g. "200".</summary>
    public string StatusKey => Status.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Where the body doesn't match the schema (or why it can't be checked); empty when it matches or there is none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSchemaErrors), nameof(SchemaHeadline))]
    public partial IReadOnlyList<SchemaError> SchemaErrors { get; private set; } = [];

    public bool HasSchemaErrors => SchemaErrors.Count > 0;

    /// <summary>The body tab's bar: the summary and the first problem, e.g. "2 problems against the 200 schema: $.id: expected integer, got string".</summary>
    public string SchemaHeadline => HasSchemaErrors ? $"{SchemaSummary}: {SchemaErrors[0]}" : "";

    [RelayCommand] void ShowSchema() => View = SchemaTab;

    /// <summary>"Matches the 2XX schema", "3 problems against the 200 schema"; empty while there's no schema or the body isn't JSON.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SchemaHeadline))]
    public partial string SchemaSummary { get; private set; } = "";

    /// <summary>A schema from this example's body (placeholders allow any value), replacing the one for exactly its status, else
    /// added for it; then the Schema tab shows it.</summary>
    [RelayCommand]
    async Task GenerateSchema()
    {
        if (_schemas is not { } schemas) return;
        var source = TextSource();
        var text = await Task.Run(() =>
        {
            try
            {
                var body = source();
                var (masked, _) = RequestTabViewModel.MaskBarePlaceholders(body);
                using var doc = JsonDocument.Parse(masked ?? MaskVariables(body));
                return JsonSchemaInference.Infer(doc.RootElement, IsPlaceholder);
            }
            catch (JsonException) { return null; }
        });
        if (text is null) return; // not JSON: the validation bar says why
        if (Schema is { } own && own.Status.Trim() == StatusKey) own.Text = text;
        else schemas.Add(new() { Status = StatusKey, Text = text });
        View = SchemaTab;
    }

    /// <summary>An empty object schema for exactly this example's status.</summary>
    [RelayCommand]
    void NewSchema()
    {
        _schemas?.Add(new() { Status = StatusKey, Text = "{\n  \"type\": \"object\"\n}" });
        View = SchemaTab;
    }

    [RelayCommand]
    void RemoveSchema()
    {
        if (Schema is { } schema) _schemas?.Remove(schema);
    }

    /// <summary>A placeholder's value isn't known until the mock fills it: any schema accepts it.</summary>
    static bool IsPlaceholder(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => RequestTabViewModel.IsPlaceholderToken(value.GetRawText()),
        JsonValueKind.String => value.GetString()!.Contains("{{", StringComparison.Ordinal),
        _ => false,
    };

    // ---- Validation ----

    [ObservableProperty] public partial string? JsonError { get; private set; }
    public int JsonErrorLine { get; private set; }
    public int JsonErrorColumn { get; private set; }

    CancellationTokenSource? _checks;

    /// <summary>JSON validation, the schema check and the filter, debounced after an edit: one snapshot, evaluated on the pool.</summary>
    async void ScheduleChecks()
    {
        if (_document is null) return; // not shown yet: checked once its document is built
        _checks?.Cancel();
        var cts = _checks = new CancellationTokenSource();
        var (json, query, schema) = (IsJson, FilterText.Trim(), IsJson ? Schema : null);
        var (schemaText, schemaKey) = (schema?.Text, schema?.Status.Trim());
        if (!json && query.Length == 0)
        {
            (JsonError, FilterDocument, FilterError, SchemaErrors, SchemaSummary) = (null, null, null, [], "");
            return;
        }
        try
        {
            await Task.Delay(Debounce, cts.Token);
            var source = TextSource();
            var ui = Thread.CurrentThread;
            var result = await Task.Run(() => Check(source(), json, query, schemaText, schemaKey, ui), cts.Token);
            if (cts.IsCancellationRequested) return;
            (JsonErrorLine, JsonErrorColumn) = result.Error is { } e ? (e.Line, e.Column) : (0, 0);
            (JsonError, FilterDocument, FilterError) = (result.Error?.Message, result.Filtered, result.FilterError);
            (SchemaErrors, SchemaSummary) = (result.SchemaErrors, result.SchemaSummary);
        }
        catch (OperationCanceledException) { }
    }

    sealed record CheckResult((string Message, int Line, int Column)? Error, TextDocument? Filtered, string? FilterError,
        IReadOnlyList<SchemaError> SchemaErrors, string SchemaSummary);

    static CheckResult Check(string text, bool json, string query, string? schemaText, string? schemaKey, Thread ui)
    {
        var error = json && !string.IsNullOrWhiteSpace(text) ? RequestTabViewModel.ValidateJson(text) : null;
        IReadOnlyList<SchemaError> schemaErrors = [];
        var summary = "";
        if (schemaText is not null && error is null && !string.IsNullOrWhiteSpace(text))
        {
            try
            {
                using var schemaDoc = JsonDocument.Parse(schemaText);
                var (masked, _) = RequestTabViewModel.MaskBarePlaceholders(text);
                using var body = JsonDocument.Parse(masked ?? MaskVariables(text));
                schemaErrors = JsonSchemaValidator.Validate(schemaDoc.RootElement, body.RootElement, skip: IsPlaceholder);
                summary = schemaErrors.Count switch
                {
                    0 => $"Matches the {schemaKey} schema",
                    1 => $"1 problem against the {schemaKey} schema",
                    var n => $"{n}{(n >= 100 ? "+" : "")} problems against the {schemaKey} schema",
                };
            }
            catch (JsonException ex)
            {
                schemaErrors = [new("schema", "The schema isn't valid JSON: " + ex.Message.Split(" Path:")[0])];
                summary = $"The {schemaKey} schema isn't valid JSON";
            }
        }
        if (query.Length == 0) return new(error, null, null, schemaErrors, summary);
        try { return new(error, ResponseViewModel.Document(JsonFilter.Apply(MaskVariables(text), query), ui), null, schemaErrors, summary); }
        catch (FormatException ex) { return new(error, null, ex.Message, schemaErrors, summary); }
    }

    // ---- Status ----

    /// <summary>"404 Not Found" (the code alone when it has no standard reason).</summary>
    public string StatusText => Enum.IsDefined((System.Net.HttpStatusCode)Status)
        ? $"{Status} {Words(((System.Net.HttpStatusCode)Status).ToString())}" : Status.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>"NotFound" → "Not Found".</summary>
    static string Words(string name) => System.Text.RegularExpressions.Regex.Replace(name, "(?<=[a-z])(?=[A-Z])", " ");

    public static ExampleViewModel From(ResponseExample e)
    {
        var vm = new ExampleViewModel { Name = e.Name, Status = e.Status, _body = e.Body ?? "" };
        vm.Headers.ReplaceAll(e.Headers.Select(KeyValueViewModel.From));
        return vm;
    }

    public ResponseExample ToModel()
    {
        var body = Body;
        return new() { Name = Name, Status = Status, Body = body.Length == 0 ? null : body, Headers = KeyValues.ToModel(Headers) };
    }
}
