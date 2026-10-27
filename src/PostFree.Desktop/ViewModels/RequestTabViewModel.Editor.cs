using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using PostFree.Core.CodeGen;
using PostFree.Core.Import;
using PostFree.Core.Model;
using PostFree.Core.Text;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.ViewModels;

/// <summary>Request editor chrome: breadcrumb, sub-tab indicators, JSON validation, code generation, cURL import/export, send variants.</summary>
public sealed partial class RequestTabViewModel
{
    public const int ParamsTab = 0, HeadersTab = 1, BodyTab = 2, AuthTab = 3, ScriptsTab = 4, SettingsTab = 5, ExamplesTab = 6;

    void InitEditor()
    {
        PropertyChanged += (_, e) => { if (IsModelProperty(e.PropertyName)) Edited(e.PropertyName); };
        Params.Changed += (_, _) => Edited(nameof(Params));
        Headers.Changed += (_, _) => Edited(nameof(Headers));
        Form.Changed += (_, _) => Edited(nameof(Form));
        Auth.PropertyChanged += (_, _) => Edited(nameof(Auth));
        ScheduleValidation();
    }

    void Edited(string? what)
    {
        switch (what)
        {
            case nameof(Params): OnPropertyChanged(nameof(ParamsHeader)); break;
            case nameof(Headers): OnPropertyChanged(nameof(HeadersHeader)); break;
            case nameof(Auth): OnPropertyChanged(nameof(HasAuth)); break;
            case nameof(PreRequestScript) or nameof(TestScript): OnPropertyChanged(nameof(HasScripts)); break;
            case nameof(BodyMode): OnPropertyChanged(nameof(HasBody)); ScheduleValidation(); break;
            case nameof(BodyRaw) or nameof(GraphQLVariables): ScheduleValidation(); break;
        }
        if (IsCodeOpen) ScheduleCode();
    }

    // ---- Sub-tab headers ----

    static string Counted(string label, IEnumerable<KeyValueViewModel> rows) =>
        rows.Count(r => r.Enabled && r.Key.Length > 0) is var n and > 0 ? $"{label} ({n})" : label;

    public string ParamsHeader => Counted("Params", Params);
    public string HeadersHeader => Counted("Headers", Headers);
    public bool HasBody => BodyMode != BodyMode.None;
    public bool HasAuth => Auth.Type is not (AuthType.Inherit or AuthType.None);
    public bool HasScripts => PreRequestScript.Length > 0 || TestScript.Length > 0;

    /// <summary>Ctrl+Alt+1…7.</summary>
    [RelayCommand]
    void SelectSubTab(object? index)
    {
        if (int.TryParse(index?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) && i is >= 0 and <= ExamplesTab) SubTab = i;
    }

    // ---- Breadcrumb ----

    /// <summary>Collection → … → parent folder.</summary>
    public IReadOnlyList<TreeItem> Crumbs => _item.Parent?.Chain() ?? [];

    /// <summary>Selects (and expands to) <paramref name="item"/> in the sidebar; this request when null.</summary>
    [RelayCommand]
    void Reveal(TreeItem? item)
    {
        item ??= _item;
        Owner.RebuildTree(item);
        if (Owner.FindNode(item) is not { } node) return;
        if (item is Folder) node.IsExpanded = true;
        node.IsSelected = true;
    }

    /// <summary>Inline rename from the breadcrumb.</summary>
    public void Rename(string name)
    {
        name = name.Trim();
        if (name.Length == 0 || name == _item.Name) return;
        if (Owner.FindNode(_item) is { } node) Owner.Rename(node, name);
        OnPropertyChanged(nameof(Crumbs));
    }

    // ---- JSON validation (debounced, off the UI thread) ----

    [ObservableProperty] public partial string? JsonError { get; private set; }
    public int JsonErrorLine { get; private set; }
    public int JsonErrorColumn { get; private set; }

    CancellationTokenSource? _validate;

    async void ScheduleValidation()
    {
        _validate?.Cancel();
        var text = BodyMode switch { BodyMode.Json => BodyRaw, BodyMode.GraphQL => GraphQLVariables, _ => "" };
        if (string.IsNullOrWhiteSpace(text))
        {
            JsonError = null;
            return;
        }
        var cts = _validate = new CancellationTokenSource();
        try
        {
            await Task.Delay(150, cts.Token);
            var result = await Task.Run(() => ValidateJson(text), cts.Token);
            if (cts.IsCancellationRequested) return;
            (JsonErrorLine, JsonErrorColumn) = result is { } r ? (r.Line, r.Column) : (0, 0);
            JsonError = result?.Message;
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Null when valid. <c>{{variables}}</c> count as valid values (masked with a same-length number first).</summary>
    public static (string Message, int Line, int Column)? ValidateJson(string text)
    {
        var masked = VarMask().Replace(text, m => "1" + new string('0', m.Length - 1));
        if (JsonFilter.TryFormat(masked, out var error) is not null || error is null) return null;
        var at = ErrorPosition().Match(error);
        // NOTE: the parser reports byte positions; for non-ASCII lines the column can be a little off.
        return at.Success
            ? (error, int.Parse(at.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(at.Groups[2].Value, CultureInfo.InvariantCulture))
            : (error, 1, 1);
    }

    [GeneratedRegex(@"\{\{[^{}]*\}\}")]
    private static partial Regex VarMask();

    [GeneratedRegex(@"^Line (\d+), position (\d+)")]
    private static partial Regex ErrorPosition();

    // ---- Code generation ----

    public static CodeTarget[] CodeTargets { get; } = Enum.GetValues<CodeTarget>();
    static CodeTarget _lastTarget;

    [ObservableProperty] public partial bool IsCodeOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CodeSyntax))]
    public partial CodeTarget CodeTarget { get; set; } = _lastTarget;

    [ObservableProperty] public partial string GeneratedCode { get; private set; } = "";

    public string CodeSyntax => CodeTarget switch
    {
        CodeTarget.CSharp => "C#",
        CodeTarget.JavaScript => "JavaScript",
        CodeTarget.Python => "Python",
        _ => "",
    };

    partial void OnIsCodeOpenChanged(bool value) => ScheduleCode(delay: 0);

    partial void OnCodeTargetChanged(CodeTarget value)
    {
        _lastTarget = value;
        ScheduleCode(delay: 0);
    }

    CancellationTokenSource? _code;

    async void ScheduleCode(int delay = 150)
    {
        _code?.Cancel();
        if (!IsCodeOpen) return;
        var cts = _code = new CancellationTokenSource();
        try
        {
            if (delay > 0) await Task.Delay(delay, cts.Token);
            var request = BuildRequest();
            var vars = Owner.CreateVariableContext(request);
            var target = CodeTarget;
            var code = await Task.Run(() => CodeGenerator.Generate(request, vars, target), cts.Token);
            if (!cts.IsCancellationRequested) GeneratedCode = code;
        }
        catch (OperationCanceledException) { }
    }

    [RelayCommand] void ToggleCode() => IsCodeOpen = !IsCodeOpen;

    [RelayCommand] void CopyCode() => CopyText(GeneratedCode);

    /// <summary>Ctrl+Shift+C: the request (variables resolved) as a curl command.</summary>
    [RelayCommand]
    void CopyAsCurl()
    {
        var request = BuildRequest();
        CopyText(CurlConverter.ToCurl(request, Owner.CreateVariableContext(request)));
    }

    static void CopyText(string text)
    {
        // The clipboard can be held by another process for a moment.
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.COMException) { }
    }

    // ---- cURL import ----

    /// <summary>A curl command pasted into the URL box: confirm, then replace method, URL, headers, body and auth.</summary>
    [RelayCommand]
    async Task ImportCurl(string? text)
    {
        RequestItem parsed;
        try { parsed = CurlConverter.Parse(text ?? ""); }
        catch (FormatException ex)
        {
            await Dialogs.ErrorAsync($"Could not read the cURL command: {ex.Message}");
            return;
        }
        var box = new Wpf.Ui.Controls.MessageBox
        {
            Title = "Import cURL?",
            Content = new System.Windows.Controls.TextBlock
            {
                Text = $"Replace this request's method, URL, headers, body and auth with the pasted command?\n\n{parsed.Method} {VariableMenu.Truncate(parsed.Url, 120)}",
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 440,
            },
            PrimaryButtonText = "Import",
            PrimaryButtonAppearance = Wpf.Ui.Controls.ControlAppearance.Primary,
            CloseButtonText = "Cancel",
            Owner = Application.Current?.MainWindow,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        if (await box.ShowDialogAsync() == Wpf.Ui.Controls.MessageBoxResult.Primary) ApplyImported(parsed);
    }

    public void ApplyImported(RequestItem r)
    {
        Method = r.Method;
        Url = r.Url; // rebuilds Params
        Headers.ReplaceAll(r.Headers.Select(KeyValueViewModel.From));
        BodyMode = r.Body.Mode;
        BodyRaw = r.Body.Raw ?? "";
        Form.ReplaceAll(r.Body.Form.Select(KeyValueViewModel.From));
        if (r.Auth.Type != AuthType.Inherit) Auth.Load(r.Auth);
        SubTab = r.Body.Mode != BodyMode.None ? BodyTab : r.Headers.Count > 0 ? HeadersTab : SubTab;
    }

    // ---- Send variants ----

    /// <summary>Sends, then saves the response body to a file.</summary>
    [RelayCommand]
    async Task SendAndDownload()
    {
        if (!await SendCoreAsync(null) || Response?.Data is not { } data) return;
        var dlg = new SaveFileDialog { Title = "Save response", FileName = DownloadName(Url, data.ContentType) };
        if (dlg.ShowDialog() != true) return;
        try { await File.WriteAllBytesAsync(dlg.FileName, data.Body); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await Dialogs.ErrorAsync($"Could not save the response: {ex.Message}");
        }
    }

    static string DownloadName(string url, string? contentType)
    {
        var path = url.Split('?', '#')[0].TrimEnd('/');
        var name = path[(path.LastIndexOf('/') + 1)..];
        if (name.Contains('.') && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !name.Contains("{{", StringComparison.Ordinal)) return name;
        var ct = contentType ?? "";
        var ext = ct.Contains("json", StringComparison.OrdinalIgnoreCase) ? ".json"
            : ct.Contains("html", StringComparison.OrdinalIgnoreCase) ? ".html"
            : ct.Contains("xml", StringComparison.OrdinalIgnoreCase) ? ".xml"
            : ct.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ? ".txt"
            : ".bin";
        return "response" + ext;
    }

    [RelayCommand] Task SendWithEnvironment(EnvironmentModel? env) => SendCoreAsync(env == WorkspaceViewModel.NoEnvironment ? null : env);

    // ---- Save as ----

    /// <summary>Every collection and folder, labelled with its path ("Shop / Orders").</summary>
    public IEnumerable<(string Label, Folder Folder)> SaveTargets()
    {
        IEnumerable<(string, Folder)> Walk(Folder f, string prefix)
        {
            var label = prefix.Length == 0 ? f.Name : $"{prefix} / {f.Name}";
            yield return (label, f);
            foreach (var sub in f.Folders)
                foreach (var x in Walk(sub, label)) yield return x;
        }
        return Owner.Workspace.Collections.SelectMany(c => Walk(c, ""));
    }

    /// <summary>Saves the edited request as a new request in <paramref name="folder"/> and opens it; this tab keeps its edits.</summary>
    [RelayCommand]
    async Task SaveAs(Folder? folder)
    {
        if (folder is null) return;
        try
        {
            var name = folder == _item.Parent ? _item.Name + " Copy" : _item.Name;
            var created = Owner.Store.CreateRequest(folder, name, Kind);
            CopyInto(BuildRequest(), created);
            Owner.Store.Save(created);
            Owner.ItemSaved(created, name, this);
            Owner.RebuildTree(created);
            Owner.Open(created);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            await Dialogs.ErrorAsync(ex.Message);
        }
    }

    static void CopyInto(RequestItem from, RequestItem to)
    {
        to.Method = from.Method;
        to.Url = from.Url;
        to.Description = from.Description;
        to.Headers = from.Headers;
        to.Body = from.Body;
        to.Auth = from.Auth;
        to.Scripts = from.Scripts;
        to.Examples = from.Examples;
        to.WebSocket = from.WebSocket;
        to.Grpc = from.Grpc;
    }

    // ---- Variables ----

    /// <summary>Ctrl+Click on a URL variable: open where it's defined (collection variables, globals or environments). Unknown ones get a new row in the active environment.</summary>
    public void EditVariable(string name, string? scope)
    {
        if (scope == "Collection")
        {
            Owner.Open(_item.Collection);
            if (Owner.SelectedTab is FolderTabViewModel folder) folder.SubTab = 3; // Variables
            return;
        }
        Owner.OpenEnvironments();
        if (Owner.SelectedTab is EnvironmentsTabViewModel envs) envs.Section = scope == "Globals" ? 1 : 0;
        if (scope is null && Owner.SelectedTab is EnvironmentsTabViewModel { Selected: { } env } && env.Variables.All(v => v.Key != name))
            env.Variables.Add(new EnvVarViewModel { Key = name });
    }

    // ---- WebSocket / gRPC message history ----

    /// <summary>Recently sent messages (this session), newest first.</summary>
    public ObservableCollection<string> MessageHistory { get; } = [];

    void Remember(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        MessageHistory.Remove(message);
        MessageHistory.Insert(0, message);
        while (MessageHistory.Count > 20) MessageHistory.RemoveAt(MessageHistory.Count - 1);
    }

    [RelayCommand]
    void UseHistory(string? message)
    {
        if (message is null) return;
        if (Kind == RequestKind.Grpc) GrpcMessage = message;
        else Composer = message;
    }
}
