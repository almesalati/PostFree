namespace PostFree.Plugins;

// The contract's own data types, so the host's internals can change without breaking plugins. They use init properties rather than
// positional records: adding a property later is not a binary break.

/// <summary>A plugin's identity, from its manifest.</summary>
public sealed record PluginIdentity
{
    /// <summary>The reverse-DNS id, such as <c>com.example.hello</c>.</summary>
    public required string Id { get; init; }
    /// <summary>The display name.</summary>
    public required string Name { get; init; }
    /// <summary>The installed version.</summary>
    public required string Version { get; init; }
    /// <summary>Who published the plugin, as the manifest claims. Not verified.</summary>
    public required string Publisher { get; init; }
}

/// <summary>What a document tab was opened with.</summary>
public sealed record PluginDocumentRequest
{
    /// <summary>The value passed to <see cref="IPluginHost.OpenDocumentAsync"/>; null when the user opened the tab.</summary>
    public string? Argument { get; init; }
}

/// <summary>A remote host, without any credentials.</summary>
public sealed record PluginHostInfo
{
    /// <summary>The host's stable id.</summary>
    public required Guid Id { get; init; }
    /// <summary>The display name.</summary>
    public required string Name { get; init; }
    /// <summary>Host name or IP address.</summary>
    public required string Address { get; init; }
    /// <summary>The SSH port.</summary>
    public int Port { get; init; } = 22;
    /// <summary>The SSH user; null is the local user name.</summary>
    public string? User { get; init; }
    /// <summary>The environment name, such as "prod"; null when none is set.</summary>
    public string? Environment { get; init; }
    /// <summary>The host's labels.</summary>
    public IReadOnlyList<string> Labels { get; init; } = [];
}

/// <summary>One HTTP header.</summary>
/// <param name="Name">The header name.</param>
/// <param name="Value">The header value.</param>
public readonly record struct PluginHeader(string Name, string Value);

/// <summary>An HTTP request as seen by a hook: resolved, secrets included.</summary>
public sealed record PluginRequest
{
    /// <summary>The name of the saved request; null when it has none.</summary>
    public string? Name { get; init; }
    /// <summary>The HTTP method.</summary>
    public required string Method { get; init; }
    /// <summary>The full URL.</summary>
    public required string Url { get; init; }
    /// <summary>The request headers.</summary>
    public IReadOnlyList<PluginHeader> Headers { get; init; } = [];
    /// <summary>The body bytes of a raw, JSON, GraphQL or URL-encoded form body. Empty when there is none, and when <see cref="StreamedBody"/> is set.
    /// Return a copy with bytes here to replace any body. The Content-Length header follows the body sent; a value you return for it is ignored.</summary>
    public ReadOnlyMemory<byte> Body { get; init; }
    /// <summary>Null when <see cref="Body"/> is the whole body. Otherwise the body is streamed from disk as it is sent (a file or a multipart form) and is not read
    /// for a hook, however small: this describes it, such as <c>file photo.png</c> or <c>multipart/form-data, 3 parts</c>. Leave it set with an empty
    /// <see cref="Body"/> to send the body as it is; clear it with an empty <see cref="Body"/> to send no body.</summary>
    public string? StreamedBody { get; init; }
}

/// <summary>A request as the user wrote it: never resolved, with no headers, body or auth.</summary>
public sealed record PluginRequestInfo
{
    /// <summary>The saved request's id, for <see cref="IPluginWorkspace.SendSavedAsync"/>. Since contract 1.1.</summary>
    public Guid Id { get; init; }
    /// <summary>The request's name.</summary>
    public required string Name { get; init; }
    /// <summary>The HTTP method, or the protocol for a request that has none, such as <c>WS</c> or <c>gRPC</c>.</summary>
    public required string Method { get; init; }
    /// <summary>The URL with its <c>{{variables}}</c> unresolved. A user name and password written into it are removed, and a query value under a name that looks secret, such as
    /// <c>token</c> or <c>api_key</c>, is masked. The rest is the user's own text.</summary>
    public required string Url { get; init; }
}

/// <summary>A request in the workspace. Since contract 1.1.</summary>
public sealed record PluginSavedRequest
{
    /// <summary>The request, with its URL unresolved and masked as described there.</summary>
    public required PluginRequestInfo Request { get; init; }
    /// <summary>The names of the collection and folders it is in, outermost first.</summary>
    public IReadOnlyList<string> Folders { get; init; } = [];
}

/// <summary>How a send went. Since contract 1.1.</summary>
public sealed record PluginRunResult
{
    /// <summary>The response; null when none arrived.</summary>
    public PluginResponse? Response { get; init; }
    /// <summary>Why there is no response, or a script's error; null when all went well.</summary>
    public string? Error { get; init; }
    /// <summary>The results of the request's tests.</summary>
    public IReadOnlyList<PluginTestResult> Tests { get; init; } = [];
}

/// <summary>One test's result. Since contract 1.1.</summary>
public sealed record PluginTestResult
{
    /// <summary>The test's name.</summary>
    public required string Name { get; init; }
    /// <summary>Whether it passed.</summary>
    public required bool Passed { get; init; }
    /// <summary>Why it failed; null when it passed.</summary>
    public string? Error { get; init; }
}

/// <summary>A snapshot of the app's current state. It holds no secrets, resolved variable values, headers, bodies or file paths.</summary>
public sealed record PluginAppState
{
    /// <summary>The open workspace's name; null when none is open.</summary>
    public string? WorkspaceName { get; init; }
    /// <summary>The active environment's name; null when none is active.</summary>
    public string? EnvironmentName { get; init; }
    /// <summary>The request in the selected tab, with its unsaved edits; null when the selected tab is not a request.</summary>
    public PluginRequestInfo? SelectedRequest { get; init; }
}

/// <summary>An HTTP response as seen by a hook or a response viewer.</summary>
public sealed record PluginResponse
{
    /// <summary>The status code.</summary>
    public required int StatusCode { get; init; }
    /// <summary>The reason phrase.</summary>
    public string ReasonPhrase { get; init; } = "";
    /// <summary>The response headers.</summary>
    public IReadOnlyList<PluginHeader> Headers { get; init; } = [];
    /// <summary>The body bytes; empty when there is none.</summary>
    public ReadOnlyMemory<byte> Body { get; init; }
    /// <summary>The time from sending to the end of the body.</summary>
    public TimeSpan Elapsed { get; init; }
}

/// <summary>The file an importer is asked to read.</summary>
public sealed record PluginImportSource
{
    /// <summary>The absolute path of the file.</summary>
    public required string FilePath { get; init; }
}

/// <summary>What an importer found.</summary>
public sealed record PluginImportResult
{
    /// <summary>The top-level folders; each becomes a collection.</summary>
    public IReadOnlyList<PluginImportFolder> Collections { get; init; } = [];
    /// <summary>Things the user should know about, such as parts of the file that were skipped.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>A folder of imported requests.</summary>
public sealed record PluginImportFolder
{
    /// <summary>The folder name.</summary>
    public required string Name { get; init; }
    /// <summary>Sub-folders.</summary>
    public IReadOnlyList<PluginImportFolder> Folders { get; init; } = [];
    /// <summary>The requests directly in this folder.</summary>
    public IReadOnlyList<PluginImportRequest> Requests { get; init; } = [];
}

/// <summary>One imported request.</summary>
public sealed record PluginImportRequest
{
    /// <summary>The request name.</summary>
    public required string Name { get; init; }
    /// <summary>The HTTP method.</summary>
    public required string Method { get; init; }
    /// <summary>The URL; it may hold <c>{{variables}}</c>.</summary>
    public required string Url { get; init; }
    /// <summary>The request headers.</summary>
    public IReadOnlyList<PluginHeader> Headers { get; init; } = [];
    /// <summary>The body text; null when there is none.</summary>
    public string? Body { get; init; }
}
