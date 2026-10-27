# Import and export

PostFree imports Postman collections and environments, Insomnia exports, OpenAPI and Swagger definitions, and cURL commands. It exports collections and folders as Postman v2.1 collections, and single requests as cURL commands or code snippets.

## Importing

### Ways to import

| How | Notes |
| --- | --- |
| File > **Import… (Postman, Insomnia, OpenAPI, cURL)** | Pick one or more files. |
| **Import** on the welcome screen | Creates a workspace first when none is open. |
| **Import…** in the context menu of the empty area of the Collections list | Same file picker. |
| Drag files onto the main window | Needs an open workspace. Every dropped file is imported. |
| Paste a cURL command into a request's URL box | Replaces that request instead of creating a new one (see [Pasting a cURL command](#pasting-a-curl-command)). |

The file picker offers `*.json`, `*.yaml`, `*.yml` and `*.txt`, or all files. The extension doesn't matter: the format is detected from the content.

### What happens

Each file is detected, converted and written to the workspace in the background, then added to the sidebar, which reveals the first new collection. An import always adds new collections and environments; it never changes existing ones. Each imported file is committed like any other change.

When all files are done, a summary appears:

```text
Added 2 collection(s), 57 request(s) and 3 environment(s).
```

followed by any warnings, prefixed with the file name (at most 20 lines are listed). A file that can't be imported is reported as `Could not import "<file>": <reason>` and leaves nothing behind: anything it had already written is removed.

### Format detection

| Content | Format |
| --- | --- |
| Starts with `curl` or `curl.exe` | cURL command |
| `_type: "export"` with a `resources` list | Insomnia v4 export |
| `type` containing `.insomnia.rest/5` | Insomnia v5 |
| `openapi` starting with `3` | OpenAPI 3.x |
| `swagger` starting with `2` | Swagger 2.0 |
| `info` object and an `item` list | Postman collection |
| A `values` list | Postman environment |

Everything except cURL may be JSON or YAML. JSON may contain comments and trailing commas. For YAML, only the first document of a multi-document file is read; anchors, aliases and merge keys (`<<`) are supported.

Anything else fails with "Not a Postman, Insomnia, OpenAPI/Swagger or cURL file."

### Postman collection (v2.1 and v2.0)

The collection becomes a new collection. Folders become folders, requests become requests, in file order.

| Postman | PostFree |
| --- | --- |
| Name, description | Collection, folder and request name and description. |
| `variable` | Collection variables. |
| Method, URL | Method and URL. A URL given only as parts (protocol, host, port, path, query) is assembled. |
| Disabled query parameters | Kept as disabled parameters. |
| Headers | Headers, with enabled state and descriptions. |
| Body `raw` | JSON body when the language is `json`; otherwise raw, with content type `application/xml`, `text/html` or `application/javascript` for the `xml`, `html` and `javascript` languages. |
| Body `urlencoded`, `formdata` | URL-encoded form, multipart form. File fields keep their paths; a field with several files becomes one row per file. Per-field content types are kept. |
| Body `file` | Binary body with the file path. |
| Body `graphql` | A GraphQL request with its query and variables. |
| Auth on the collection, folders and requests | Basic, Bearer, API key, Digest, NTLM, OAuth 2.0 and No auth. A missing auth means Inherit. |
| `prerequest` and `test` scripts on the collection, folders and requests | Pre-request and post-response scripts. |
| Saved responses | Examples (name, status code, headers, body). |

Auth types not in the list become Inherit. Other Postman fields are ignored. Scripts are imported as written; they use the `pm` API, which PostFree implements only in part (see the [pm API reference](pm-api.md)).

### Postman environment

The environment becomes a new environment with its variables and their enabled state. Variables of type `secret` are marked secret: their values go to your local state on this machine and are left empty in the committed file. See [Variables](variables.md).

### Insomnia (v4 and v5)

Insomnia v4 exports (JSON or YAML) and v5 YAML files (collections and environment files) are supported.

| Insomnia | PostFree |
| --- | --- |
| Workspace / collection | A collection. A v4 export with several workspaces gives one collection each; resources without their workspace go into a collection named `Insomnia`. |
| Request folder | A folder (with its description and auth). |
| HTTP request | An HTTP request with method, URL, query parameters (disabled ones kept), headers, body, auth and description. |
| Request with an `application/graphql` body | A GraphQL request with query and variables. |
| WebSocket request | A WebSocket request with URL, headers, auth and its saved messages. |
| gRPC request | A gRPC request: host, service and method, metadata and message. TLS comes from a `grpcs://` or `https://` URL. |
| Base environment | Collection variables of the new collection; an environment when the file has no requests. |
| Sub-environments | Environments. Secret values go to local state. Nested objects become dotted names (`auth.user`). |
| Folder environment | Merged into the collection variables (with a warning). |
| Embedded API spec | Imported as OpenAPI (see below). |

Items are ordered by Insomnia's sort key. Bodies map by MIME type: URL-encoded and multipart forms (file fields keep the file name), `application/json` as a JSON body, `application/octet-stream` as a binary body, anything else as raw with its content type.

Auth: basic, digest, NTLM, bearer, API key (header or query), OAuth 2.0 (authorization code, client credentials and password grants) and none.

Template syntax is converted:

| Insomnia | PostFree |
| --- | --- |
| `{{ _.name }}`, `{{ name }}` | `{{name}}` |
| `{% faker 'randomEmail' %}` | `{{$randomEmail}}` |
| `{% uuid 'v4' %}` (also v1) | `{{$uuid}}` |
| `{% now 'iso-8601' %}`, `'millis'`, `'unix'` | `{{$now iso}}`, `{{$now unixms}}`, `{{$now unix}}` |
| `{% now 'custom', 'YYYY-MM-DD' %}` | `{{$now "yyyy-MM-dd"}}` (common moment.js tokens are translated) |
| `{% prompt 'Title', 'Label', 'default', …, mask, save %}` | `{{$prompt "Label" default="default" secret remember}}` |

See [Dynamic variables](dynamic-variables.md) for these variables.

Not imported, each reported as a warning:

- Other template tags (`{% … %}`) are kept as text.
- Insomnia scripts (the `insomnia.*` API).
- gRPC proto files: those requests are set to server reflection. A gRPC request without a selected method is skipped.
- API key auth sent as a cookie becomes a header; other OAuth 2.0 grants keep their URLs and client but need a grant type; unsupported auth types inherit.
- Secrets of the base environment, when it becomes collection variables (collection variables are committed, so the value is left empty).
- Unknown v4 resource types are skipped with a count. Cookie jars are not imported.

### OpenAPI 3.x and Swagger 2.0

The definition becomes one collection named after `info.title` (default `API`), with `info.description`.

| Definition | PostFree |
| --- | --- |
| First server URL (server variables filled with their defaults); Swagger `schemes`, `host` and `basePath` (https when no scheme) | Collection variable `baseUrl`. |
| Several servers | Also one environment per server, each setting `baseUrl`, named after the server description or URL. |
| Tags | A folder per operation's first tag, with the tag description. Untagged operations go to the collection root. |
| Operation | A request named after `summary`, else `operationId`, else `METHOD /path`, with the operation description. |
| Path | `{{baseUrl}}/path`, with `{param}` turned into `{{param}}`. |
| Path parameters | Collection variables, set to the parameter's example or default value. |
| Query parameters | Appended to the URL with their example value: required ones enabled, optional ones disabled. |
| Header parameters | Headers: required ones enabled, optional ones disabled. |
| Request body (the first media type) | JSON media types become a JSON body; form types become form fields; anything else a raw body with that content type. |
| Swagger `body` and `formData` parameters | A body of the first `consumes` media type (JSON when there is none), or a form: multipart when it has file fields or `consumes` says so, else URL-encoded. |
| Security | Root `security` sets the collection auth; an operation's `security` sets the request auth; an empty list means No auth. |

Parameters declared on the path apply to all its operations unless the operation redefines them. `$ref`s inside the file are followed.

Request bodies come from the media type's `example`, else its first `examples` entry, else a sample generated from the schema: `example`, `default`, `const` or the first `enum` value when present, otherwise a placeholder by type (`"string"`, `0`, `false`, dates like `2024-01-01`, `user@example.com` for emails). `allOf` is merged, `oneOf` and `anyOf` use the first choice, and generation stops 8 levels deep or after 2,000 nodes.

Security schemes:

| Scheme | Auth with placeholders |
| --- | --- |
| HTTP basic (or Swagger `basic`) | Basic, `{{username}}` / `{{password}}` |
| HTTP bearer | Bearer, `{{bearerToken}}` |
| HTTP digest | Digest, `{{username}}` / `{{password}}` |
| API key in a header or query | API key, `{{apiKey}}` |
| OAuth 2.0 authorization code, client credentials, password | OAuth 2.0 with the URLs and scopes, `{{clientId}}` / `{{clientSecret}}` |

Fill the placeholders in an environment. Other schemes, implicit OAuth 2.0 flows and references to other files or URLs are not imported and are listed as warnings. Response definitions are not imported as examples.

### cURL

A file whose content starts with `curl` becomes a collection named after the file, with one request named `METHOD URL`. Only one command per file is read. See [cURL parsing](#curl-parsing) for what is understood.

### Pasting a cURL command

Paste a cURL command (for example from a browser's "Copy as cURL") into a request's URL box. Instead of inserting the text, PostFree asks "Import cURL?": "Replace this request's method, URL, headers, body and auth with the pasted command?". **Import** replaces them in the open tab. Auth is replaced only when the command carries credentials. An unreadable command shows "Could not read the cURL command: …".

### cURL parsing

Bash, Windows cmd (`^` escapes and line continuations) and PowerShell (`` ` `` line continuations) commands are understood, including `'…'`, `"…"` and `$'…'` quoting and `\` line continuations.

| Option | Becomes |
| --- | --- |
| URL argument or `--url` | The URL. Without a scheme, `http://` is added (unless it starts with `{{`). |
| `-X`, `--request` | The method. |
| `-H`, `--header` | A header. A header without a colon (such as `-H 'X-Foo;'`) is skipped. |
| `-A`, `--user-agent` / `-e`, `--referer` / `-b`, `--cookie` | `User-Agent`, `Referer`, `Cookie` header. |
| `-d`, `--data`, `--data-raw`, `--data-binary`, `--data-ascii` | The body. Several are joined with `&`. |
| `--data-urlencode` | Body data, URL-encoded. |
| `--json` | A JSON body plus `Content-Type` and `Accept: application/json`. |
| `-F`, `--form`, `--form-string` | Multipart form fields; `@path` is a file, `;type=` sets the field's content type. |
| `-G`, `--get` | Moves the data to the query string. |
| `-I`, `--head` | Method `HEAD`. |
| `-u`, `--user` | Basic auth; Digest with `--digest`, NTLM with `--ntlm`. |

Without `-X`, the method is `POST` when there is data or a form, otherwise `GET`. The body becomes JSON when the `Content-Type` says JSON (or, without a `Content-Type`, when the data is valid JSON starting with `{` or `[`), a URL-encoded form when the `Content-Type` says so (or, without one, when every data part looks like `key=value`), and raw text otherwise.

An `Authorization: Bearer …` or `Authorization: Basic …` header becomes the request's auth and is removed from the headers.

Flags for compression, TLS checks, redirects, output and verbosity (such as `--compressed`, `-k`, `-L`, `-s`, `-v`, `-i`, `-o`) are accepted and ignored.

## Exporting

| Export | Where | Result |
| --- | --- | --- |
| Postman v2.1 collection | Context menu of a collection or folder > **Export** > **Postman v2.1…** | `<name>.postman_collection.json`. A folder is exported as a collection. |
| cURL command | **Copy as cURL** in the request's send menu (Ctrl+Shift+C), or **Copy** > **As cURL** on a request in the sidebar | A bash `curl` command on the clipboard, with variables resolved. |
| Code snippet | **Generate code** in the request's send menu (Ctrl+Alt+C) | See [Code snippets](code-snippets.md). |
| Response body | **Save to file…** in the response pane, or **Send and download** | See [Responses](responses.md). |
| Preferences | Preferences > Data > **Export…** | See [Preferences](preferences.md). |

### Postman v2.1 export

The export uses the saved collection, not unsaved edits. It contains:

- Names, descriptions and the folder tree.
- Collection variables.
- Auth on the collection, folders and requests (Inherit is left out, so Postman inherits too).
- Method, URL, headers (with enabled state and descriptions) and disabled query parameters.
- Bodies: JSON and raw (with the language), URL-encoded and multipart forms (file fields as `src`), binary file and GraphQL.
- Pre-request and post-response scripts. Postman has one script per stage, so a stage with several steps is exported as the enabled steps joined together, each under a `// step: <name>` comment line. Disabled steps are left out.
- Examples as saved responses.

WebSocket and gRPC requests have no Postman v2.1 equivalent: they are exported as plain requests with their method and URL, without their WebSocket or gRPC settings. Environments are not exported.
