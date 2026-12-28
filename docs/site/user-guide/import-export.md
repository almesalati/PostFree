# Import and export

PostFree imports Postman collections and environments, Insomnia exports, OpenAPI and Swagger definitions, and cURL commands. It exports any selection of collections, folders and requests as Postman v2.1, OpenAPI 3.1, Insomnia v4, HAR 1.2, `.http` files or a cURL script, and single requests as cURL commands or code snippets.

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

Each file is detected, converted and written to the workspace in the background, then added to the sidebar, which selects the first new collection. An import always adds new collections and environments; it never changes existing ones. Each imported file is committed like any other change.

Environments that come with a collection are locked to it: they are offered only for its requests, and the sidebar lists them while that collection is selected (see [Variables](variables.md)). If there is only one, it is active when you open the collection's requests. Environment files picked together with a single collection are locked to it as well. An environment file imported on its own, or with several collections, stays shared by every collection; lock it from its menu if you want.

When all files are done, a report lists every file with its detected format, what was added and where it went:

```text
Added 1 collection, 57 requests and 3 environments from 2 of 3 files.

Could not import "notes.txt": Not a Postman, Insomnia, OpenAPI/Swagger or cURL file.

shop.yaml (Insomnia v5 file)
• Collection "Shop": 57 requests in 6 folders, 12 variables (Variables in its menu)
• Environments "Dev", "Production": only for "Shop", pick one in the toolbar
• 2 secret values kept on this computer only, not in the workspace files
! You already had a collection named "Shop". It was not changed; this is a second one.

staging.json (Postman environment)
• Environment "Staging": only for "Shop"
```

Lines that start with `!` need your attention: something was not imported as it was, or the collection was already there (at most 100 warnings are listed per file). Files that could not be imported come first, with the reason, and leave nothing behind: anything already written is removed. If you cancel an import, the files after it are listed as not read.

### Format detection

| Content | Format |
| --- | --- |
| Starts with `curl` or `curl.exe`, after any `#` comment lines | cURL commands |
| `_type: "export"` with a `resources` list | Insomnia v4 export |
| `type` containing `.insomnia.rest/5` | Insomnia v5 |
| `openapi` starting with `3` | OpenAPI 3.x |
| `swagger` starting with `2` | Swagger 2.0 |
| `info` object and an `item` list | Postman collection |
| A `values` list of `key` rows | Postman environment |

A Postman collection or environment wrapped in `{"collection": …}` or `{"environment": …}`, as Postman's API returns it, is read too.

Everything except cURL may be JSON or YAML. JSON may contain comments and trailing commas. For YAML, only the first document of a multi-document file is read; anchors, aliases and merge keys (`<<`) are supported.

Anything else fails with "Not a Postman, Insomnia, OpenAPI/Swagger or cURL file." A Postman Collection v1 file has to be exported again as v2.1. A file without any request or environment is refused.

### Postman collection (v2.1 and v2.0)

The collection becomes a new collection. Folders become folders, requests become requests, in file order.

| Postman | PostFree |
| --- | --- |
| Name, description | Collection, folder and request name and description. |
| `variable` | Collection variables. Values of type `secret` go to your local state and are left empty in the committed file. |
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

Auth types not in the list become Inherit, with a warning. Other Postman fields are ignored. Scripts are imported with `pm.` calls renamed to `pf.` (export renames them back); PostFree implements the API only in part (see the [pf API reference](pf-api.md)).

### Postman environment

The environment becomes a new environment with its variables and their enabled state. Variables of type `secret` are marked secret: their values go to your local state on this machine and are left empty in the committed file. See [Variables](variables.md).

### Insomnia (v4 and v5)

Insomnia v4 exports (JSON or YAML) and v5 YAML files (collections and environment files) are supported.

| Insomnia | PostFree |
| --- | --- |
| Workspace / collection | A collection. A v4 export with several workspaces gives one collection each; resources without their workspace go into a collection named `Insomnia`. |
| Description, auth and scripts of the collection | The collection's own. |
| Headers of the collection and of folders | Added to each request inside that doesn't set them itself. |
| Request folder | A folder (with its description and auth). |
| HTTP request | An HTTP request with method, URL, query parameters (disabled ones kept), path parameters, headers, body, auth, description and examples. |
| Request with an `application/graphql` body | A GraphQL request with query and variables. |
| WebSocket request | A WebSocket request with URL, headers, auth and its saved messages. |
| Socket.IO request | A Socket.IO request with URL, path, headers, auth, event listeners and message. |
| gRPC request | A gRPC request: host, service and method, metadata and message. TLS comes from a `grpcs://` or `https://` URL. |
| Base environment | With sub-environments: collection variables of the new collection, which apply whichever environment is active. On its own: an environment locked to the collection. |
| Sub-environments | Environments locked to the collection. Nested objects become dotted names (`auth.user`). |
| Global environment file | Shared environments. Each sub-environment also gets the base values it doesn't set. |
| Secret and confidential values | Kept in local state on this machine and left empty in the committed file. |
| Folder environment | Merged into the collection variables (with a warning, which names the variables that have another value there). |
| Pre-request and after-response scripts of requests and folders | Pre-request and post-response scripts, with `insomnia.` calls renamed to `pf.` and `insomnia.baseEnvironment` to `pf.collectionVariables` (`pf.environment` when the base environment is the only one). |
| Embedded API spec | Imported as OpenAPI (see below). |

Items are ordered by Insomnia's sort key. Bodies map by MIME type: URL-encoded and multipart forms (file fields keep the file name), `application/json` as a JSON body, `application/octet-stream` as a binary body, anything else as raw with its content type.

Auth: basic, digest, NTLM, bearer, API key (header or query), OAuth 2.0 (authorization code, client credentials and password grants) and none.

Template syntax is converted:

| Insomnia | PostFree |
| --- | --- |
| `{{ _.name }}`, `{{ _['name'] }}`, `{{ name }}` | `{{name}}` |
| `{% faker 'randomEmail' %}` | `{{$randomEmail}}` |
| `{% uuid 'v4' %}` (also v1) | `{{$uuid}}` |
| `{% now 'iso-8601' %}`, `'millis'`, `'unix'` | `{{$now iso}}`, `{{$now unixms}}`, `{{$now unix}}` |
| `{% now 'custom', 'YYYY-MM-DD' %}` | `{{$now "yyyy-MM-dd"}}` (common moment.js tokens are translated) |
| `{% prompt 'Title', 'Label', 'default', …, mask, save %}` | `{{$prompt "Label" default="default" secret remember}}` |

See [Dynamic variables](dynamic-variables.md) for these variables.

Not imported, each reported as a warning:

- Other template tags (`{% … %}`) and filters (`{{ name | upper }}`) are kept as text.
- Script lines that use Insomnia-only APIs (`insomnia.parentFolders`, `insomnia.cookies`, `insomnia.vault`) are imported as written and fail when they run, until rewritten.
- gRPC proto files the export doesn't hold: those requests are set to server reflection. The ones it holds are written to `protos/<name>/` in the workspace and the requests use them. A gRPC request without a selected method is skipped.
- API key auth sent as a cookie becomes a header; other OAuth 2.0 grants keep their URLs and client but need a grant type; unsupported auth types inherit.
- Vault secrets: an export doesn't have their values, so `vault.…` variables are imported empty.
- Unknown v4 resource types and test suites are skipped with a count, and so are requests the file doesn't link to any collection. Cookie jars are not imported.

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

Parameters declared on the path apply to all its operations unless the operation redefines them. `$ref`s inside the file are followed, and so are relative ones to `.json`, `.yaml` and `.yml` files on this computer (`paths/pets.yaml`, `../shared/schemas.json#/Pet`), so a definition split over several files imports whole: pick its main file.

Request bodies come from the media type's `example`, else its first `examples` entry, else a sample generated from the schema: `example`, `default`, `const` or the first `enum` value when present, otherwise a placeholder by type (`"string"`, `0`, `false`, dates like `2024-01-01`, `user@example.com` for emails). `allOf` is merged, `oneOf` and `anyOf` use the first choice, and generation stops 8 levels deep or after 2,000 nodes.

Security schemes:

| Scheme | Auth with placeholders |
| --- | --- |
| HTTP basic (or Swagger `basic`) | Basic, `{{username}}` / `{{password}}` |
| HTTP bearer | Bearer, `{{bearerToken}}` |
| HTTP digest | Digest, `{{username}}` / `{{password}}` |
| API key in a header or query | API key, `{{apiKey}}` |
| OAuth 2.0 authorization code, client credentials, password | OAuth 2.0 with the URLs and scopes, `{{clientId}}` / `{{clientSecret}}` |

Fill the placeholders in an environment. Other schemes, implicit OAuth 2.0 flows, and references to URLs, absolute paths or files that can't be read are not imported and are listed as warnings. Response definitions are not imported as examples.

### cURL

A file whose content starts with `curl` becomes a collection named after the file, with a request for each command: a script, a browser's "Copy all as cURL" or PostFree's own cURL export. A command starts on a line of its own. Its request is named after the comment line right above it (`# List users`), else `METHOD URL`. Commands that can't be read are left out and listed as warnings. See [cURL parsing](#curl-parsing) for what is understood.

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
| Collections, folders and requests | File > **Export…**, or **Export…** in the context menu of a collection, folder or request, opens the Export dialog | One of the formats below. |
| One collection, folder or request in one step | **Export as** > a format in its context menu in the sidebar | That item and what is under it, in the format, saved where you choose. |
| To the clipboard | **Copy as** > a format in the context menu of a collection, folder or request | The same text Export as writes (the first file of a format that writes several), on the clipboard. |
| PostFree bundle | **Export as** > **PostFree bundle (.zip)…** on a collection, folder or request; **Export…** on rows of the Databases, Message brokers and Remote hosts panes; **Export snippets…** in the Snippets menu; File > **Export workspace as a bundle…** | A zip of the items' workspace files, for another PostFree workspace. See [PostFree bundles](#postfree-bundles). |
| cURL command | **Copy as cURL** in the request's send menu (Ctrl+Shift+C), or **Copy** > **As cURL** on a request in the sidebar | A bash `curl` command on the clipboard, with variables resolved. |
| Code snippet | **Generate code** in the request's send menu (Ctrl+Alt+C) | See [Code snippets](code-snippets.md). |
| Response body | **Save to file…** in the response pane, or **Send and download** | See [Responses](responses.md). |
| Preferences | Preferences > Data > **Export…** | See [Preferences](preferences.md). |

### PostFree bundles

A bundle is a `.zip` of workspace files at their places in the workspace (`collections/…`, `environments/…`, `databases/…`, `brokers/…`, `hosts/…`, `scripts/…`, `ansible/…`) with a `postfree-bundle.json` manifest, for handing items to a workspace that doesn't share your git repository. It holds what the files hold: no passwords, tokens or other secrets (those stay in `.postfree/` on your computer), so the receiver enters their own.

- A collection, folder or request goes with the workspace's environments; anything goes with the folder and group files above it, so it lands in the same folders.
- **File > Import…** takes a bundle (drop it on the window, too). Items that aren't in the workspace yet are added. For items it already has (the same id, whatever their name or folder now), you choose: **Keep mine**, or **Replace** with the bundle's. A folder or group it already has receives the bundle's new items wherever it is now, even renamed or moved. Files without an id (scripts, playbooks) match by their path.
- The import is committed like any change, and teammates get it through sync.

### Export dialog

The export uses the saved workspace, not unsaved edits. Pick what to export: a collection or folder brings everything under it; a request on its own brings its folders along as structure, without their other requests. Several collections go into one file.

| Format | File | Keeps | Leaves out |
| --- | --- | --- | --- |
| Postman v2.1 | `<name>.postman_collection.json`, plus `<environment>.postman_environment.json` per selected environment | Everything listed under [Postman v2.1 export](#postman-v21-export). Several collections become top-level folders of one collection named after the workspace, with their variables merged (the first of a name wins). | WebSocket and gRPC settings. |
| OpenAPI 3.1 | `<name>.openapi.json` | A path per URL (`{{id}}` becomes the path parameter `{id}`), the method, query parameters, headers (enabled ones required, disabled ones optional), request bodies as examples (form fields with a schema), saved examples as responses, the folder as tag, auth as security schemes (basic, bearer, digest, API key, OAuth 2.0). A leading `{{baseUrl}}` (or `scheme://host`) becomes a server; its variable's current value is the server variable's default. | WebSocket and gRPC requests, methods OpenAPI doesn't have, NTLM auth, scripts, nested folders below the first level, and a second request with the same path and method. No schemas are inferred from JSON bodies. |
| Insomnia v4 | `<name>.insomnia.json` | A workspace per collection with its variables as the base environment, folders, HTTP, GraphQL, WebSocket (with saved messages) and gRPC requests, headers and disabled query parameters with their enabled state, bodies, auth, descriptions; selected environments as sub-environments (secret variables marked secret). Imports back into PostFree. | Scripts (Insomnia uses its own API), examples, request settings. A collection's auth moves to its top-level folders and requests that inherit. gRPC proto files (Insomnia uses reflection). |
| HAR 1.2 | `<name>.har` | One entry per HTTP and GraphQL request: method, URL, query string, the headers that would be sent (enabled ones plus auth), the body; the folder path as the entry comment. | Responses (each entry has an empty one), disabled headers and parameters, WebSocket and gRPC requests. |
| HTTP file | `<name>.http`, plus `http-client.env.json` for the selected environments | For the VS Code REST Client and JetBrains HTTP Client: `###` before each request with `# @name`, the folder path as a comment, collection variables as `@name = value`, method, URL, the headers that would be sent, Basic and Digest auth as `Authorization: Basic user password`, bodies (forms as `key=value&…` or multipart parts, files as `< path`). | Disabled headers and parameters, NTLM auth, WebSocket and gRPC requests. The REST Client reads environments from its settings, not `http-client.env.json`: copy them across. |
| cURL script | `<name>.sh` | A `#!/usr/bin/env bash` script with one `curl` command per HTTP and GraphQL request (the same command as **Copy as cURL**), under a comment with its folder path and name. | WebSocket and gRPC requests. With variables kept, `{{name}}` is not substituted by the shell. |

`<name>` is the collection's name, or the workspace's when several collections are exported.

**Variables.** By default `{{name}}` placeholders are kept. With variables resolved, they are replaced through the globals, the collection variables and the active environment (including its local current values). Dynamic variables such as `{{$guid}}` get one generated value each.

**Secrets.** Unless you include secrets, no secret value is written: secret variables of the active environment stay `{{name}}` when resolving, secret environment variables are exported empty, and auth passwords, tokens, API key values and client secrets are written empty unless they are a `{{placeholder}}`, which is kept. With secrets included, secret environment values come from your local state, for every environment you export; one with no value on this computer is exported empty. Values typed directly into headers (such as an `Authorization` header) are not treated as secrets.

#### Using the dialog

Open it with **File** > **Export…** (also in the command palette) or with **Export…** in the sidebar context menu of a collection, folder or request. From the sidebar, that item starts out checked; from the File menu, the item selected in the sidebar does.

- **Items**: every collection, folder and request, each with a checkbox. Checking a collection or folder checks everything under it; one with only part of its contents checked shows a partial check.
- **Search**: filters the tree by name or URL with fuzzy matching (`usrs` finds `Users`). The folders above each match stay visible and open. **Select all** and **Select none** act on the rows the search shows.
- **Format**: the formats in the table above, each with a short description.
- **Environments**: the environments to include. Only formats that carry environments enable these checkboxes.
- **Resolve variables with the active environment**: see *Variables* above. Disabled while no environment is active.
- **Include secret values**: off by default. While it is on, the dialog warns that secrets will be written in plain text.

The footer shows what will be exported, such as "12 requests in 2 collections and 3 folders". **Preview**, under the options, lists the files the export will write with their sizes and shows the start of the first, a moment after each change (and **Export…** writes exactly those). **Export…** asks where to save, suggesting the file name and opening in the folder you exported to last. When a format produces several files, the first goes where you chose and the others are saved next to it under their own names. After saving, **Show in folder** opens that folder. The dialog starts on the format you used last. The tree is the workspace as it was when the dialog opened.

#### Export as

**Export as** in the sidebar context menu of a collection, folder or request lists the formats. Picking one exports that item (with everything under it) in one step: it asks where to save (the folder you exported to last), writes the files, and a notification says where they went; click it to open the folder. It exports no environments, keeps `{{variables}}` as they are and leaves secrets out; for those options use **Export…**.

**Again.** An export of one collection from the dialog is remembered for that collection (on this computer): its format, the items and environments checked, whether variables were resolved, and the file. The dialog opened on that collection starts with those choices, and **Export as** > **Again: … to …** writes the same export to the same file in one click (secrets are always left out of it, even if they were included that time).

### Postman v2.1 export

The export uses the saved collection, not unsaved edits. It contains:

- Names, descriptions and the folder tree.
- Collection variables.
- Auth on the collection, folders and requests (Inherit is left out, so Postman inherits too).
- Method, URL, headers (with enabled state and descriptions) and disabled query parameters.
- Bodies: JSON and raw (with the language), URL-encoded and multipart forms (file fields as `src`), binary file and GraphQL.
- Pre-request and post-response scripts. Postman has one script per stage, so a stage with several steps is exported as the enabled steps joined together, each under a `// step: <name>` comment line. Disabled steps are left out.
- Examples as saved responses.

WebSocket and gRPC requests have no Postman v2.1 equivalent: they are exported as plain requests with their method and URL, without their WebSocket or gRPC settings. Environments are exported only from the Export dialog, as Postman environment files (secret variables as type `secret`).
