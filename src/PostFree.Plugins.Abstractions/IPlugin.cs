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

/// <summary>Runs around each HTTP request sent from a request tab; not collection runs, monitors, a script's <c>pm.sendRequest</c> or WebSocket, gRPC and other sessions. Implemented by plugins. Hooks are called off the UI thread and may run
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
