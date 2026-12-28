using System.Text.Json;

namespace PostFree.Plugins;

/// <summary>A plugin's entry point. The type named by <c>entryType</c> in <c>plugin.json</c> implements this and has a public
/// parameterless constructor. It is created once, the first time one of the plugin's contributions is used.</summary>
public interface IPlugin
{
    /// <summary>Registers a handler for every contribution declared in the manifest. Runs off the UI thread, once per run of the app,
    /// inside a time budget. <paramref name="cancellationToken"/> is cancelled when the budget ends, and registering afterwards throws.
    /// Do slow work later, on first use. A failure here marks the plugin as faulted for this run; the host carries on.</summary>
    /// <param name="context">The plugin's view of the host. Valid for the life of the app, so it can be kept.</param>
    /// <param name="cancellationToken">Cancelled when the activation budget ends.</param>
    Task ActivateAsync(IPluginContext context, CancellationToken cancellationToken);
}

/// <summary>What the host gives a plugin. Implemented by the host only.</summary>
public interface IPluginContext
{
    /// <summary>This plugin's identity, from its manifest.</summary>
    PluginIdentity Plugin { get; }

    /// <summary>Writes to the host's log, tagged with this plugin. Never put secrets in a message.</summary>
    IPluginLogger Logger { get; }

    /// <summary>A folder private to this plugin, kept across updates. It exists when activation starts. It is local to this user
    /// and machine and is never part of a workspace.</summary>
    string DataFolder { get; }

    /// <summary>The small set of things a plugin can ask the host to do.</summary>
    IPluginHost Host { get; }

    /// <summary>Registers the handler of a declared command. The handler runs off the UI thread.</summary>
    /// <param name="id">The contribution id from <c>contributions.commands</c>.</param>
    /// <param name="handler">Runs when the command is invoked.</param>
    /// <exception cref="ArgumentException">The manifest does not declare this id, or it is already registered.</exception>
    /// <exception cref="InvalidOperationException">Activation has ended.</exception>
    void RegisterCommand(string id, Func<CancellationToken, Task> handler);

    /// <summary>Registers the view factory of a declared sidebar pane. The factory runs on the UI thread, must be quick and must return
    /// an Avalonia <c>Control</c>; the host verifies this and shows an error in its place otherwise.</summary>
    /// <param name="id">The contribution id from <c>contributions.panes</c>.</param>
    /// <param name="createView">Creates the view.</param>
    /// <exception cref="ArgumentException">The manifest does not declare this id, or it is already registered.</exception>
    /// <exception cref="InvalidOperationException">Activation has ended.</exception>
    void RegisterPane(string id, Func<object> createView);

    /// <summary>Registers the view factory of a declared document tab. Same rules as <see cref="RegisterPane"/>:
    /// UI thread, and the result must be an Avalonia <c>Control</c>.</summary>
    /// <param name="id">The contribution id from <c>contributions.documents</c>.</param>
    /// <param name="createView">Creates the view for one opened tab.</param>
    /// <exception cref="ArgumentException">The manifest does not declare this id, or it is already registered.</exception>
    /// <exception cref="InvalidOperationException">Activation has ended.</exception>
    void RegisterDocument(string id, Func<PluginDocumentRequest, object> createView);

    /// <summary>Registers the view factory of a declared Preferences page. Same rules as <see cref="RegisterPane"/>:
    /// UI thread, and the result must be an Avalonia <c>Control</c>.</summary>
    /// <param name="id">The contribution id from <c>contributions.optionsPages</c>.</param>
    /// <param name="createView">Creates the view.</param>
    /// <exception cref="ArgumentException">The manifest does not declare this id, or it is already registered.</exception>
    /// <exception cref="InvalidOperationException">Activation has ended.</exception>
    void RegisterOptionsPage(string id, Func<object> createView);

    /// <summary>Registers the handler of a declared Remote hosts action. The handler runs off the UI thread, once per selected host.</summary>
    /// <param name="id">The contribution id from <c>contributions.hostActions</c>.</param>
    /// <param name="handler">Runs when the action is invoked on a host.</param>
    /// <exception cref="ArgumentException">The manifest does not declare this id, or it is already registered.</exception>
    /// <exception cref="InvalidOperationException">Activation has ended.</exception>
    void RegisterHostAction(string id, Func<PluginHostInfo, CancellationToken, Task> handler);

    /// <summary>Registers the implementation of a declared request hook.</summary>
    /// <param name="id">The contribution id from <c>contributions.requestHooks</c>.</param>
    /// <param name="hook">The hook.</param>
    /// <exception cref="ArgumentException">The manifest does not declare this id, or it is already registered.</exception>
    /// <exception cref="InvalidOperationException">Activation has ended.</exception>
    void RegisterRequestHook(string id, IRequestHook hook);

    /// <summary>Registers the implementation of a declared importer.</summary>
    /// <param name="id">The contribution id from <c>contributions.importers</c>.</param>
    /// <param name="importer">The importer.</param>
    /// <exception cref="ArgumentException">The manifest does not declare this id, or it is already registered.</exception>
    /// <exception cref="InvalidOperationException">Activation has ended.</exception>
    void RegisterImporter(string id, IImporter importer);

    /// <summary>Takes the handle of a declared status bar item. The item shows the manifest's title from app start, before the plugin has activated, because showing it must not
    /// run plugin code; use the handle to change its text once the plugin is running.</summary>
    /// <param name="id">The contribution id from <c>contributions.statusBarItems</c>.</param>
    /// <returns>The handle. It can be kept and used from any thread for the life of the app.</returns>
    /// <exception cref="ArgumentException">The manifest does not declare this id, or it is already registered.</exception>
    /// <exception cref="InvalidOperationException">Activation has ended.</exception>
    IPluginStatusBarItem RegisterStatusBarItem(string id);

    /// <summary>Registers the handler of a declared entry in a request's right-click menu in the sidebar. The handler runs off the UI thread.</summary>
    /// <param name="id">The contribution id from <c>contributions.requestMenuItems</c>.</param>
    /// <param name="handler">Runs when the entry is chosen, with the request it was chosen on.</param>
    /// <exception cref="ArgumentException">The manifest does not declare this id, or it is already registered.</exception>
    /// <exception cref="InvalidOperationException">Activation has ended.</exception>
    void RegisterRequestMenuItem(string id, Func<PluginRequestInfo, CancellationToken, Task> handler);

    /// <summary>Registers the view factory of a declared response viewer. It runs on the UI thread when the user first picks the viewer on a matching response, and its result must be an
    /// Avalonia <c>Control</c>, like <see cref="RegisterPane"/>. The body can be large and the factory must stay quick: return a view at once and read
    /// <see cref="PluginResponse.Body"/> off the UI thread. An exception shows an error in place of the view.</summary>
    /// <param name="id">The contribution id from <c>contributions.responseViewers</c>.</param>
    /// <param name="createView">Creates the view for one response. The response is read-only.</param>
    /// <exception cref="ArgumentException">The manifest does not declare this id, or it is already registered.</exception>
    /// <exception cref="InvalidOperationException">Activation has ended.</exception>
    void RegisterResponseViewer(string id, Func<PluginResponse, object> createView);

    /// <summary>Registers the handler of a declared MCP tool, which MCP clients on this computer can call while the app's MCP server is on. It runs off the UI thread, possibly concurrently.
    /// Since contract 1.1.</summary>
    /// <param name="id">The contribution id from <c>contributions.mcpTools</c>.</param>
    /// <param name="handler">Gets the call's arguments, a JSON object the client filled in from the manifest's <c>inputSchema</c>. Check it: the app doesn't. Returns the text the client reads;
    /// an exception's message reaches the client as the tool's error.</param>
    /// <exception cref="ArgumentException">The manifest does not declare this id, or it is already registered.</exception>
    /// <exception cref="InvalidOperationException">Activation has ended.</exception>
    void RegisterMcpTool(string id, Func<JsonElement, CancellationToken, Task<string>> handler);
}

/// <summary>A status bar item this plugin registered. Callable from any thread. Implemented by the host only.</summary>
public interface IPluginStatusBarItem
{
    /// <summary>Changes the item's text. Frequent calls are fine: the item shows the latest one.</summary>
    /// <param name="text">The text, kept short; null goes back to the manifest's title.</param>
    void SetText(string? text);
}

/// <summary>What a plugin can ask the host to do. Callable from any thread. Implemented by the host only.</summary>
public interface IPluginHost
{
    /// <summary>Shows a short, non-blocking message to the user.</summary>
    /// <param name="message">The text to show.</param>
    /// <param name="kind">How it is presented.</param>
    void ShowNotice(string message, PluginNoticeKind kind = PluginNoticeKind.Info);

    /// <summary>Opens a document tab this plugin declared.</summary>
    /// <param name="documentId">The contribution id from <c>contributions.documents</c> of this plugin.</param>
    /// <param name="argument">Handed to the view factory in <see cref="PluginDocumentRequest.Argument"/>.</param>
    /// <param name="cancellationToken">Cancels the wait for the tab to open.</param>
    /// <exception cref="ArgumentException">This plugin's manifest does not declare the id.</exception>
    Task OpenDocumentAsync(string documentId, string? argument, CancellationToken cancellationToken);

    /// <summary>Reads the app's current state as a snapshot. It never holds secrets, resolved variable values, headers, bodies or file paths.</summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    Task<PluginAppState> GetAppStateAsync(CancellationToken cancellationToken);

    /// <summary>Asks to be told when <see cref="PluginAppState"/> changes. The callback runs off the UI thread with the new state, one call at a time for this subscription. Changes close
    /// together arrive as one call with the latest state, and a state equal to the last one delivered is skipped, so don't count calls. It has a short time budget and a token that is cancelled when
    /// that ends; one that never returns gets no more calls, and an exception is logged. Nothing is called for the state at the moment of subscribing: read that with <see cref="GetAppStateAsync"/>.</summary>
    /// <param name="onChanged">Called with the new state.</param>
    /// <returns>Dispose it to stop. Otherwise the subscription lasts for the life of the app.</returns>
    IDisposable SubscribeAppState(Func<PluginAppState, CancellationToken, Task> onChanged);

    /// <summary>The open workspace's requests and variables. Each member needs a permission declared in the manifest's <c>permissions</c>. Since contract 1.1.</summary>
    IPluginWorkspace Workspace { get; }

    /// <summary>Asks the user for one line of text. Since contract 1.1.</summary>
    /// <param name="title">The dialog's title. The plugin's name is shown with it.</param>
    /// <param name="message">What to type.</param>
    /// <param name="initialValue">The text to start with.</param>
    /// <param name="cancellationToken">Ends the wait; the dialog stays until the user closes it.</param>
    /// <returns>The text, possibly empty; null when the user cancelled.</returns>
    Task<string?> PromptAsync(string title, string message, string? initialValue, CancellationToken cancellationToken);

    /// <summary>Asks the user to confirm something. Since contract 1.1.</summary>
    /// <param name="title">The dialog's title. The plugin's name is shown with it.</param>
    /// <param name="message">What will happen.</param>
    /// <param name="cancellationToken">Ends the wait; the dialog stays until the user closes it.</param>
    /// <returns>True when the user agreed.</returns>
    Task<bool> ConfirmAsync(string title, string message, CancellationToken cancellationToken);

    /// <summary>Puts text on the clipboard. Since contract 1.1.</summary>
    /// <param name="text">The text.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    Task CopyTextAsync(string text, CancellationToken cancellationToken);
}

/// <summary>What a plugin can do with the open workspace. Callable from any thread. Every member throws <see cref="InvalidOperationException"/> when the manifest lacks the
/// permission it names or no workspace is open. Implemented by the host only. Since contract 1.1.</summary>
public interface IPluginWorkspace
{
    /// <summary>Lists the saved requests, in sidebar order. Needs the <c>requests</c> permission.</summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    Task<IReadOnlyList<PluginSavedRequest>> ListRequestsAsync(CancellationToken cancellationToken);

    /// <summary>Sends a saved HTTP or GraphQL request with the active environment, its scripts and auth included, without opening a tab. Unsaved edits aren't sent and request hooks don't run.
    /// Variables its scripts set are kept, as for the Send button. Needs the <c>requests</c> permission.</summary>
    /// <param name="requestId">From <see cref="PluginSavedRequest.Request"/> or <see cref="PluginRequestInfo.Id"/>.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <exception cref="ArgumentException">There is no such request, or it is of another kind.</exception>
    Task<PluginRunResult> SendSavedAsync(Guid requestId, CancellationToken cancellationToken);

    /// <summary>Sends a request that isn't saved, through the app: its proxy, certificates and cookies apply, and <c>{{variables}}</c> resolve from the active environment and the globals.
    /// Needs the <c>requests</c> permission.</summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <exception cref="System.IO.InvalidDataException">The request isn't usable, such as an invalid method.</exception>
    Task<PluginRunResult> SendAsync(PluginImportRequest request, CancellationToken cancellationToken);

    /// <summary>Adds collections to the workspace, as an importer does and under the same checks. Needs the <c>requests</c> permission.</summary>
    /// <param name="collections">What to add. Its warnings are ignored: show a notice instead.</param>
    /// <param name="cancellationToken">Cancels the wait before anything is written.</param>
    /// <exception cref="System.IO.InvalidDataException">Something in it isn't acceptable, or it couldn't be written. Nothing was added.</exception>
    Task AddCollectionsAsync(PluginImportResult collections, CancellationToken cancellationToken);

    /// <summary>Reads a variable as a request would resolve it: the active environment, then the globals. It can be a secret. Needs the <c>variables</c> permission.</summary>
    /// <param name="name">The variable's name, without braces.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The value; null when there is no such variable.</returns>
    Task<string?> GetVariableAsync(string name, CancellationToken cancellationToken);

    /// <summary>Sets a variable's current value in the active environment, as a script does: on this computer only, never in the workspace's files. Needs the <c>variables</c> permission.</summary>
    /// <param name="name">The variable's name, without braces.</param>
    /// <param name="value">The value. It is protected like a secret when the environment marks the variable as one.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <exception cref="InvalidOperationException">No environment is active.</exception>
    Task SetVariableAsync(string name, string value, CancellationToken cancellationToken);
}

/// <summary>The host's log, as seen by one plugin. Implemented by the host only.</summary>
public interface IPluginLogger
{
    /// <summary>Writes one log line.</summary>
    /// <param name="level">The severity.</param>
    /// <param name="message">The text. Never put secrets here.</param>
    /// <param name="exception">The related exception, if any.</param>
    void Log(PluginLogLevel level, string message, Exception? exception = null);
}

/// <summary>Severity of a log line.</summary>
public enum PluginLogLevel
{
    /// <summary>Normal operation.</summary>
    Info,
    /// <summary>Something unexpected that the plugin handled.</summary>
    Warning,
    /// <summary>An operation failed.</summary>
    Error,
}

/// <summary>How a notice is presented.</summary>
public enum PluginNoticeKind
{
    /// <summary>Neutral information.</summary>
    Info,
    /// <summary>Something finished well.</summary>
    Success,
    /// <summary>Something needs attention.</summary>
    Warning,
    /// <summary>Something failed.</summary>
    Error,
}

/// <summary>Runs around each HTTP request sent from a request tab, and of collection runs and monitors on this computer when the manifest declares the hook <c>unattended</c> (since contract 1.2); not a script's <c>pf.sendRequest</c> or WebSocket, gRPC and other sessions. Implemented by plugins. Hooks are called off the UI thread and may run
/// concurrently, so keep them thread-safe. Each call gets a token that is cancelled when its time budget ends; the host stops waiting then
/// and carries on without the hook, so a slow or failing hook never blocks a send. The values are fully resolved and include secrets
/// (for example an Authorization header): do not log them or send them anywhere the user did not ask for.</summary>
public interface IRequestHook
{
    /// <summary>Called just before a request is sent, with its variables, auth and headers already resolved. Cookies from the jar and Digest or NTLM credentials are added
    /// later, while sending, so they are not here. A change affects this one send only, never the saved request. The console names your plugin and what it changed.</summary>
    /// <param name="request">The request as it would be sent. Immutable: to change it, return a copy made with <c>with</c>.</param>
    /// <param name="cancellationToken">Cancelled when the time budget ends or the send is cancelled.</param>
    /// <returns>The request to send instead, or null to leave it unchanged.</returns>
    Task<PluginRequest?> BeforeSendAsync(PluginRequest request, CancellationToken cancellationToken);

    /// <summary>Called when a response has arrived. It cannot change the response.</summary>
    /// <param name="request">The request as sent.</param>
    /// <param name="response">The response.</param>
    /// <param name="cancellationToken">Cancelled when the time budget ends.</param>
    Task AfterResponseAsync(PluginRequest request, PluginResponse response, CancellationToken cancellationToken);
}

/// <summary>Turns a file into folders of requests. Implemented by plugins. Called off the UI thread, with a token that is cancelled
/// when the user cancels or the time budget ends.</summary>
public interface IImporter
{
    /// <summary>Reads the source and returns what it holds. The host writes the result to the workspace; an importer does not.
    /// Throw to report that the file cannot be imported; the message is shown to the user.</summary>
    /// <param name="source">The file to read.</param>
    /// <param name="cancellationToken">Cancelled when the user cancels or the budget ends.</param>
    Task<PluginImportResult> ImportAsync(PluginImportSource source, CancellationToken cancellationToken);
}
