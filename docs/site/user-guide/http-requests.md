# HTTP requests

An HTTP request tab has a breadcrumb, the request line (method, URL, **Send**, **Save**), the editor sub-tabs and the response. The response appears below the editor, or beside it with **View > Request beside response** (Ctrl+Alt+L). The response pane is described in [Response viewer](responses.md).

Create a request with Ctrl+N or any of the **New** commands (see [Workspaces](workspaces.md#creating-items)).

## Breadcrumb

The top line shows the request's collection and folders, then its name and description. Click a collection or folder to reveal it in the sidebar. Click the name to rename the request (Enter applies, Esc cancels) and the description box to edit a one-line description; the full description editor is under **Settings**.

With little room, the folders in the middle fold into **…**; click it to list them. A description shows its first line as plain text, and its Markdown marks appear when you click it to edit.

## Method

The method box lists GET, POST, PUT, PATCH, DELETE, HEAD, OPTIONS and TRACE, and accepts any custom method you type. Methods are saved in upper case.

## URL

Type the URL, using `{{variables}}` anywhere (for example `{{baseUrl}}/users`). Ctrl+L focuses the URL box. Variables are highlighted as you type; see [Variables and environments](variables.md#variables-in-editors).

**Extract to variable**: select part of the URL (or of any text box, cell or body that takes variables), right-click and choose **Extract to variable…**. Name it and pick where it goes (the environment the request uses, its collection, or the globals); the selection becomes `{{name}}`. See [Variables and environments](variables.md#extract-and-set-as-variable).

**Pasting a cURL command** into the URL box doesn't insert the text: PostFree asks "Import cURL?" and, if you confirm with **Import**, replaces the request's method, URL, headers, body and auth with the command's.

## Params

**Params** (Ctrl+Alt+1) edits the URL's query string as rows. The URL and the rows stay in sync both ways: typing in the URL updates the rows, editing a row rewrites the URL. The tab header shows the number of enabled params.

![A GET request with its query string shown as rows in the Params tab](../images/user-guide/http-request-params.png)

Unchecking a row removes it from the URL but keeps it in the request (saved with its position), so checking it again puts it back where it was. Keys and values are not URL-encoded by the grid, so `{{variables}}` stay exactly as typed.

### Path variables

A path segment that starts with `:` is a path variable: `{{baseUrl}}/users/:id/posts/:postId`. Each one gets a row under **Path variables** in the Params tab as you type it, with a value and a description. When the request is sent, `:id` is replaced by its value, which can hold `{{variables}}` (`{{userId}}`). A path variable with an empty value is sent as written.

Only the path counts: `:8080` in a host, and `:name` in the query string or fragment, are left alone. Path variables are saved with the request, imported from and exported to Postman collections (`url.variable`), used by **Copy as cURL** and generated code, and exported to OpenAPI as path parameters (`/users/{id}`).

## Headers

**Headers** (Ctrl+Alt+2) is a key-value grid. Ctrl+Space in a key suggests common header names, and in a value suggests values for that header. The tab header shows the number of enabled headers.

Some headers are added by PostFree when you don't set them:

| Header | Added when |
|---|---|
| `Content-Type` | The body has one (see [Body](#body)). A `Content-Type` header you set wins over the body's. |
| `Authorization` (or the API key header) | The request's auth produces one, and you haven't set that header yourself. See [Authentication](authentication.md). |
| `User-Agent: PostFree/1.0` | You haven't set a `User-Agent`. Preferences > General > User-Agent changes the value. |
| `Cache-Control: no-cache` | Preferences > General > Send no-cache is on (off by default) and you haven't set a `Cache-Control`. |
| `Cookie` | The workspace's cookie jar has cookies for the URL. See [Cookies](cookies.md). |

### Working with key-value grids

Params, headers, form fields, collection variables, globals and environment variables all use the same grid:

- The checkbox on each row enables or disables it; the checkbox in the header row enables or disables all. Space toggles the row's checkbox when it has focus.
- Drag a row by its grip to reorder.
- Params, headers and form rows have a **Description** column. The cell shows one line; the button at its end (always shown when the description runs over several lines) opens it in a Markdown editor with a **Preview** of the rendered text: tables, lists, code and links. Descriptions open rendered, empty ones ready to type.
- **Bulk edit** switches the grid to text: one `key: value` per line, and a line starting with `//` is disabled. **Preferences > General > Bulk editor for headers** opens header tables as text by default.
- The right-click menu has **Cut**, **Copy**, **Paste**, **Copy rows** (**Row**, **All as JSON**, **All as key: value**, **All as .env**), **Paste rows** (a JSON object, a JSON array of `{key, value}` objects, a `.env` file, or `key: value` lines), **Duplicate row**, **Enable row** / **Disable row**, **Delete row**, **Extract to variable…** (with text selected in a cell) and **Insert variable**.

## Body

**Body** (Ctrl+Alt+3) has a body type selector. A dot on the tab header shows that the request has a body.

| Body type | What is sent | Default `Content-Type` |
|---|---|---|
| `None` | No body. | none |
| `Raw` | The text as typed, UTF-8. | `text/plain` |
| `Json` | The text as typed, UTF-8, edited in a JSON editor. | `application/json` |
| `FormUrlEncoded` | The enabled rows as `key=value&…`. | `application/x-www-form-urlencoded` |
| `FormData` | A multipart body with one part per enabled row, in row order. | `multipart/form-data` with a generated boundary |
| `Binary` | The contents of a file, streamed from disk. | `application/octet-stream` |
| `GraphQL` | `{"query": …, "variables": …}` as JSON, sent as POST. See [GraphQL](graphql.md). | `application/json` |

`{{variables}}` are resolved in every body type: in the text, in form keys and values, in file paths and in the content type.

**Content-Type override**: for `Raw`, `Json` and `Binary`, a box next to the type selector sets the body's content type (for example `application/xml` for a raw XML body).

**Json**: **Beautify** (Ctrl+Alt+F) indents the body and **Minify** removes whitespace. While you type, the body is checked for JSON errors and an error bar shows the first problem; click it to jump to the position. `{{variables}}` used as values (unquoted) don't count as errors.

![A POST request with a JSON body in the Body tab](../images/user-guide/http-request-body.png)

**FormData** rows have extra controls:

- **File**: the value is a file path, sent as a file part with the file's name.
- The browse button picks files; picking several adds one row per file under the same key.
- **Content-Type**: this part's content type. Empty means `text/plain` for text parts, and for file parts a type guessed from the file extension (`application/octet-stream` for unknown extensions).
- A warning marks a file that doesn't exist. A path that still contains unresolved `{{variables}}` is checked when the request is sent instead.

**Binary**: type a file path or use **Browse**. The file is streamed while sending, never read into memory first.

## Auth, Scripts, Settings and Examples

| Tab | Shortcut | Contents |
|---|---|---|
| **Auth** | Ctrl+Alt+4 | The request's authentication. A dot shows that the request sets its own. See [Authentication](authentication.md). |
| **Scripts** | Ctrl+Alt+5 | Pre-request and post-response scripts. See [Scripts](scripts.md). |
| **Settings** | Ctrl+Alt+6 | The request's description and its own timeout, redirect, certificate and HTTP version settings. A dot shows that it overrides a default. See [Request options](#request-options). |
| **Examples** | Ctrl+Alt+7 | Saved example responses. See [Examples](#examples). |

## Sending

Click **Send** or press Ctrl+Enter. While the request runs, **Send** becomes **Cancel** (Esc). A cancelled request shows "Request cancelled."

When you send, PostFree:

1. builds the request from the tab as it is now, including unsaved edits;
2. asks for any `{{$prompt}}` values (see [Dynamic variables](dynamic-variables.md#prompt));
3. runs the pre-request scripts of the collection, each folder and the request, in that order;
4. resolves variables and sends the request;
5. runs the post-response scripts in the same order;
6. shows the response, test results and console output.

Environment variables that scripts set during the send become current values of the active environment. The cookie jar is saved after every send.

The arrow next to **Send** has more options:

| Entry | Action |
|---|---|
| **Send** | Same as the button. |
| **Send and download** | Sends, then asks where to save the response body. The file name comes from the URL, or `response` with an extension that matches the content type. |
| **Send with environment** | Sends once with the environment you pick instead of the active one. Script changes to that environment are not kept. |
| **Copy as cURL** | Copies the request as a curl command, variables resolved (Ctrl+Shift+C). |
| **Generate code** | Opens the code snippet panel (Ctrl+Alt+C). See [Code snippets](code-snippets.md). |

## Saving

Ctrl+S or **Save** writes the request to its file. The arrow next to **Save** has **Save as**, which lists every collection and folder: the edited request is saved as a new request there and opened in its own tab, while the current tab keeps its edits. Saving as into the same folder names the copy "<name> Copy".

Unsaved edits survive restarts as drafts. See [Workspaces](workspaces.md#drafts-and-unsaved-changes).

## Examples

**Examples** holds saved responses for the request. Mock servers return them. See [Mock servers](mocks.md).

- **New example** adds an empty one ("New Example", status 200).
- **Save current response as example** copies the last response's status, headers and body, named after the status line.
- **Delete example** removes the selected one.

Each example has a name, a status code, and three tabs. Examples are saved with the request.

| Tab | What it does |
| --- | --- |
| **Body** | The body, editable, highlighted from the example's `Content-Type` (JSON when there is none). JSON blocks fold, and `Ctrl+F` / `Ctrl+H` find and replace. For JSON: **Beautify** and **Minify**, the body size, a JSONPath **Filter** box (the read-only result replaces the editor until you clear the box), and a red bar for invalid JSON: click it to go to the error. |
| **Tree** | JSON bodies only: the body as a tree, read-only, with the response tree's keys and menu (copy value, key or JSONPath, filter by a path, expand all). It is rebuilt from your edits each time you open it. |
| **Headers** | The response headers. |
| **Schema** | JSON bodies only: the request's JSON Schema for this example's status. See [Response schemas](#response-schemas). |

Placeholders such as `{{request.path.id}}` or `{{$randomInt}}` can stand where a JSON value goes, without quotes (`"count": {{request.body.count}}`): validation, the tree and the filter read them as numbers. **Beautify** and **Minify** leave a body with unquoted placeholders as it is. See [Mock servers](mocks.md#the-response) for what the mock puts in their place.

Large bodies (several MB) open, scroll and edit without stalling: the editor works on the body in place, and the editor's document, folding, validation, tree and filter are built off the UI thread. In a body with very many blocks, only the outermost 5,000 fold.

### Response schemas

A request can hold a JSON Schema per response status, describing what it returns. Every example is checked against the schema for its status as you edit, off the UI thread.

- **Which schema:** the one keyed with the example's own status (`200`), else its class (`2XX`), else `default`. Several examples can share one schema, for example a `2XX` schema for `200` and `201`.
- **Generate from this example** infers a schema from the body: the types, the keys every object has as required (keys missing from some items of an array are optional), array items merged across all elements, and the formats of strings that are clearly dates, times, UUIDs, emails or URIs. **Regenerate** replaces the schema for the example's exact status; **Start empty** begins with `{"type": "object"}`; **Remove** deletes it.
- **Schema for status** changes which statuses the schema covers (`200`, `2XX` or `default`).
- **Problems** are listed next to the schema with the JSONPath of each value, such as `$.users[1].id: expected integer, got string`. In the **Body** tab, an amber bar shows how many there are and the first one; click it to open the **Schema** tab.
- Placeholders such as `{{request.path.id}}` stand for values not known until the mock fills them, so any schema accepts them.

Supported keywords: `type`, `enum`, `const`, `properties`, `required`, `additionalProperties`, `patternProperties`, `propertyNames`, `minProperties` / `maxProperties`, `dependentRequired`, `items` (a schema, or a draft-07 tuple with `additionalItems`), `prefixItems`, `contains` (with `minContains` / `maxContains`), `minItems` / `maxItems`, `uniqueItems`, `minLength` / `maxLength`, `pattern`, `format` (`date-time`, `date`, `time`, `email`, `uri`, `uri-reference`, `uuid`, `ipv4`, `ipv6`, `hostname`), `minimum` / `maximum` and their exclusive forms (including draft 4's boolean ones), `multipleOf`, `allOf`, `anyOf`, `oneOf`, `not`, `if` / `then` / `else`, boolean schemas, OpenAPI 3.0's `nullable`, and local `$ref` (`#/$defs/…`, `#/definitions/…`, `#/components/schemas/…`). Remote references, `$dynamicRef`, `$anchor` and `unevaluatedProperties` / `unevaluatedItems` are not checked: values pass them.

Schemas are saved with the request (see [Request files](../workspace-format/files.md#response-schemas)).

## Request options

These are the defaults for every request in the app, set in **Preferences > General** (under **Request / Response**) and **Preferences > Proxy**. See [Preferences](preferences.md).

A request can override some of them under **Request settings** in its **Settings** tab: **Request timeout (ms)**, **Follow redirects**, **Maximum redirects**, **Verify SSL certificates** and **HTTP version**. Overrides are saved with the request, and the collection runner and monitors use them too. **Reset to defaults** removes them. The proxy can only be set for the whole app.

| Setting | Default | Effect |
|---|---|---|
| **Validate certificates** | On | Off: self-signed and expired TLS certificates are accepted. Applies to HTTP, WebSocket and gRPC. |
| **Follow redirects** | On | Follow redirect responses automatically. |
| **Maximum redirects** | 10 | How many redirects to follow (1 to 100). |
| **Request timeout (ms)** | 0 | Covers the whole exchange including the body download. 0 means no timeout. A timed-out request shows "Request timed out after … s". |
| **Preferred HTTP version** | Default | `1.1` is used exactly. `2` and `3` are preferred, and fall back to an older version when the server doesn't offer them. |
| **Proxy > Mode** | System | `System` uses the operating system's proxy settings, `None` connects directly, `Manual` uses the addresses below. |
| **HTTP proxy** / **HTTPS proxy** | empty | Manual mode: the proxy for `http://`/`ws://` and for `https://`/`wss://` URLs, as `host:port` or a URL. Empty connects directly. |
| **No proxy for** | `localhost,127.0.0.1,::1` | Manual mode: comma-separated hosts that connect directly. `example.com` also matches its subdomains, `*.internal` matches a domain and its subdomains, `host:8080` matches that port only, and `*` matches everything. |

Responses compressed with gzip, deflate or Brotli are decompressed automatically.

Requests using Digest or NTLM auth use a fresh connection for every send.
