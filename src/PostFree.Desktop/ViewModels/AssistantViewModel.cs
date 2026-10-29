using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Assistant;
using PostFree.Core.Http;
using PostFree.Core.Import;
using PostFree.Core.Model;
using PostFree.Core.Scripting;

namespace PostFree.Desktop.ViewModels;

/// <summary>What an assistant reply's code block can become.</summary>
public enum AssistantInsert { None, Tests, PreRequest, Request }

/// <summary>
/// The optional assistant (Tools > Assistant): actions on the active request (write tests, explain the response or error, write
/// a pre-request script), a new request from a description, and a chat. Off until the user picks a provider and model; then
/// only what an action or message needs is sent, redacted (<see cref="AssistantPrompts"/>), to the provider they chose. The API
/// key is kept as a <see cref="SecretProtector"/> token in the app settings. Replies stream in, shown at most every 50 ms.
/// </summary>
public sealed partial class AssistantViewModel : ObservableObject
{
    // Infinite: AssistantClient times out per read (TimeoutSeconds), so a long streamed answer isn't cut off.
    static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    static readonly AssistantClient Client = new(Http);

    readonly MainViewModel _main;
    readonly AppSettings _settings;
    CancellationTokenSource? _cts;
    Task? _keyLoaded;

    public AssistantViewModel(MainViewModel main, AppSettings settings)
    {
        _main = main;
        _settings = settings;
        var s = settings.Assistant;
        Provider = s.Provider;
        BaseUrl = s.BaseUrl;
        Model = s.Model;
        ShowSettings = !IsConfigured;
        // Unprotect may start a process (keyring) or touch DPAPI: off the UI thread, awaited before the first send.
        if (settings.AssistantKey is { } token) _keyLoaded = LoadKeyAsync(token);
    }

    async Task LoadKeyAsync(string token) => ApiKey = await Task.Run(() => SecretProtector.Unprotect(token)) ?? "";

    public string Title => "Assistant";
    public IReadOnlyList<AssistantPreset> Presets => AssistantSettings.Presets;
    public IReadOnlyList<AssistantProvider> Providers { get; } = [AssistantProvider.OpenAICompatible, AssistantProvider.Anthropic];

    [ObservableProperty] public partial AssistantProvider Provider { get; set; }
    [ObservableProperty] public partial string BaseUrl { get; set; } = "";
    [ObservableProperty] public partial string Model { get; set; } = "";
    [ObservableProperty] public partial string ApiKey { get; set; } = "";
    [ObservableProperty] public partial IReadOnlyList<string> Models { get; set; } = [];
    [ObservableProperty] public partial bool ShowSettings { get; set; }
    [ObservableProperty] public partial string? SettingsStatus { get; set; }
    /// <summary>Chat messages carry the active request and its last response (redacted).</summary>
    [ObservableProperty] public partial bool IncludeRequest { get; set; } = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty] public partial string Input { get; set; } = "";

    public ObservableCollection<AssistantChatItem> Messages { get; } = [];

    AssistantSettings Current => _settings.Assistant with { Provider = Provider, BaseUrl = BaseUrl.Trim(), Model = Model.Trim() };
    public bool IsConfigured => Current.EffectiveModel.Length > 0;
    public string ProviderSummary => !IsConfigured ? "Not set up"
        : Uri.TryCreate(Current.EffectiveBaseUrl, UriKind.Absolute, out var url) ? $"{Current.EffectiveModel} · {url.Host}" : Current.EffectiveModel;

    partial void OnProviderChanged(AssistantProvider value) => OnPropertyChanged(nameof(IsConfigured));
    partial void OnModelChanged(string value) => OnPropertyChanged(nameof(IsConfigured));

    // ---- Settings ----

    [RelayCommand]
    void ApplyPreset(AssistantPreset? preset)
    {
        if (preset is null) return;
        var s = AssistantSettings.From(preset);
        (Provider, BaseUrl, Model, Models) = (s.Provider, s.BaseUrl, s.Model, []);
    }

    [RelayCommand]
    async Task SaveSettings()
    {
        SettingsStatus = null;
        var (key, previous) = (ApiKey, _settings.AssistantKey);
        try
        {
            _settings.AssistantKey = key.Length == 0 ? null : await Task.Run(() => SecretProtector.Protect(key, previous));
            if (key.Length == 0 && previous is not null) _ = Task.Run(() => SecretProtector.Delete(previous));
        }
        catch (IOException ex)
        {
            SettingsStatus = ex.Message;
            return;
        }
        _settings.Assistant = Current;
        _settings.Save();
        OnPropertyChanged(nameof(ProviderSummary));
        ShowSettings = !IsConfigured;
        SettingsStatus = IsConfigured ? "Saved." : "Saved. Pick a model to use the assistant.";
    }

    [RelayCommand]
    async Task LoadModels()
    {
        SettingsStatus = "Loading models…";
        try
        {
            Models = await Task.Run(() => Client.ListModelsAsync(Current, ApiKey));
            if (Model.Length == 0 && Models.Count > 0) Model = Models[0];
            SettingsStatus = Models.Count == 0 ? "The provider listed no models." : $"{Models.Count} models.";
        }
        catch (Exception ex) when (ex is AssistantException or HttpRequestException or UriFormatException or InvalidOperationException)
        {
            SettingsStatus = ex.Message;
        }
    }

    // ---- Actions on the active request ----

    /// <summary>The request the actions work on: the selected tab, or (with the Assistant tab selected) the request tab used last.</summary>
    RequestTabViewModel? ActiveTab => _main.Workspace is { } ws
        ? ws.SelectedTab as RequestTabViewModel ?? _main.RecentTabs.OfType<RequestTabViewModel>().FirstOrDefault(ws.Tabs.Contains)
        : null;

    [RelayCommand]
    Task GenerateTests()
    {
        if (ActiveTab is not { Response.Shown.Data: { } data } tab) return Hint("Send a request first: tests are written from its response.");
        return Run($"Write tests for {tab.Title}", AssistantPrompts.GenerateTests(tab.BuildRequest(), data), AssistantInsert.Tests, tab);
    }

    /// <summary>Explains the active tab's error when it failed, else its response.</summary>
    [RelayCommand]
    public Task Explain()
    {
        if (ActiveTab is not { Response: { } response } tab) return Hint("Send a request first: the assistant explains its response or error.");
        var shown = response.Shown;
        var prompt = shown.Error is not null || shown.Data is null || shown.StatusCode >= 400
            ? AssistantPrompts.ExplainError(tab.BuildRequest(), shown.Data, shown.Error, response.Console)
            : AssistantPrompts.ExplainResponse(tab.BuildRequest(), shown.Data);
        return Run($"Explain the response of {tab.Title}", prompt, AssistantInsert.None, tab);
    }

    [RelayCommand]
    Task WritePreRequest()
    {
        if (ActiveTab is not { } tab) return Hint("Open a request first.");
        if (TakeInput() is not { } instruction) return Hint("Describe what the pre-request script should do in the box below, then click again.");
        return Run($"Pre-request script for {tab.Title}: {instruction}", AssistantPrompts.WritePreRequestScript(tab.BuildRequest(), instruction), AssistantInsert.PreRequest, tab);
    }

    [RelayCommand]
    Task NewRequest()
    {
        if (TakeInput() is not { } description) return Hint("Describe the request in the box below (API, endpoint, parameters), then click again.");
        return Run($"New request: {description}", AssistantPrompts.GenerateRequest(description), AssistantInsert.Request, null);
    }

    [RelayCommand]
    Task Send()
    {
        if (TakeInput() is not { } text) return Task.CompletedTask;
        List<AssistantMessage> history = [.. Messages.Where(m => m.IsChat && m.Error is null).Select(m => new AssistantMessage(m.Role, m.Text))];
        history.Add(new(AssistantRole.User, text));
        var tab = IncludeRequest ? ActiveTab : null;
        var prompt = AssistantPrompts.Chat(history, tab?.BuildRequest(), tab?.Response?.Shown.Data);
        return Run(text, prompt, AssistantInsert.None, tab, chat: true);
    }

    [RelayCommand(CanExecute = nameof(IsBusy))] void Stop() => _cts?.Cancel();

    [RelayCommand]
    void ClearChat()
    {
        _cts?.Cancel();
        Messages.Clear();
    }

    [RelayCommand] static void CopyMessage(AssistantChatItem? item) { if (item is not null) _ = Ui.CopyTextAsync(item.Code ?? item.Text); }

    /// <summary>Puts a reply's code where it belongs: a new script step of the request it was written for, or a new request.</summary>
    [RelayCommand]
    async Task Insert(AssistantChatItem? item)
    {
        if (item?.Code is not { } code) return;
        var ws = _main.Workspace;
        if (item.Insert == AssistantInsert.Request)
        {
            RequestItem parsed;
            try { parsed = CurlConverter.Parse(code); }
            catch (FormatException ex)
            {
                item.Error = $"The reply isn't a cURL command PostFree can read: {ex.Message}";
                return;
            }
            await _main.NewRequestFromAsync(parsed);
            item.Inserted = true;
            return;
        }
        if (item.Target is not { } tab || ws is null || !ws.Tabs.Contains(tab))
        {
            item.Error = "That request's tab is closed.";
            return;
        }
        tab.AddScriptStep(item.Insert == AssistantInsert.Tests ? ScriptStage.PostResponse : ScriptStage.PreRequest, "Assistant", code);
        ws.SelectedTab = tab;
        item.Inserted = true;
    }

    string? TakeInput()
    {
        var text = Input.Trim();
        if (text.Length == 0) return null;
        Input = "";
        return text;
    }

    Task Hint(string text)
    {
        Messages.Add(new AssistantChatItem(AssistantRole.Assistant, text) { IsChat = false });
        return Task.CompletedTask;
    }

    async Task Run(string asked, AssistantPrompt prompt, AssistantInsert insert, RequestTabViewModel? target, bool chat = false)
    {
        if (!IsConfigured)
        {
            ShowSettings = true;
            SettingsStatus = "Pick a provider and a model first.";
            return;
        }
        if (IsBusy) return;
        if (_keyLoaded is { } loading) await loading;
        Messages.Add(new AssistantChatItem(AssistantRole.User, asked) { IsChat = chat });
        var reply = new AssistantChatItem(AssistantRole.Assistant, "") { IsChat = chat, Insert = insert, Target = target, IsStreaming = true };
        Messages.Add(reply);
        var (settings, key) = (Current, ApiKey);
        using var cts = _cts = new CancellationTokenSource();
        IsBusy = true;
        var text = new StringBuilder();
        string Snapshot() { lock (text) return text.ToString(); }
        var flush = Ui.StartTimer(TimeSpan.FromMilliseconds(50), () => reply.Text = Snapshot());
        try
        {
            await Task.Run(async () =>
            {
                await foreach (var delta in Client.StreamAsync(settings, key, prompt.Messages, prompt.System, cts.Token).ConfigureAwait(false))
                    lock (text) text.Append(delta);
            }, cts.Token);
        }
        catch (OperationCanceledException) { reply.Error = "Stopped."; }
        catch (Exception ex) when (ex is AssistantException or HttpRequestException or UriFormatException or InvalidOperationException) { reply.Error = ex.Message; }
        finally
        {
            flush.Dispose();
            reply.Text = Snapshot();
            reply.IsStreaming = false;
            if (insert != AssistantInsert.None && reply.Error is null) reply.Code = AssistantPrompts.ExtractCode(reply.Text);
            IsBusy = false;
            _cts = null;
        }
    }
}

/// <summary>One message in the assistant window: what was asked, or a (streaming) reply with an optional code block to insert.</summary>
public sealed partial class AssistantChatItem(AssistantRole role, string text) : ObservableObject
{
    public AssistantRole Role { get; } = role;
    public bool IsUser => Role == AssistantRole.User;
    /// <summary>Part of the conversation sent back as history (chat messages, not action prompts or hints).</summary>
    public bool IsChat { get; init; }
    public AssistantInsert Insert { get; init; }
    /// <summary>The request tab an action was run on (where its code goes).</summary>
    public RequestTabViewModel? Target { get; init; }

    [ObservableProperty] public partial string Text { get; set; } = text;
    [ObservableProperty] public partial bool IsStreaming { get; set; }
    [ObservableProperty] public partial string? Error { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInsert))]
    public partial string? Code { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInsert))]
    public partial bool Inserted { get; set; }

    public bool CanInsert => Code is not null && !Inserted;
    public string InsertLabel => Insert switch
    {
        AssistantInsert.Tests => "Add as post-response step",
        AssistantInsert.PreRequest => "Add as pre-request step",
        AssistantInsert.Request => "Create request",
        _ => "",
    };
}
