# Code snippets

PostFree generates code that sends the same request it would send: same method, URL, headers, auth and body. Snippets are available for HTTP and GraphQL requests.

## Opening the code panel

In a request tab, open the code panel with any of:

- the **Code snippet** toggle button at the end of the request line,
- **Generate code** in the menu next to **Send**,
- Ctrl+Alt+C.

The panel opens beside the request editor. Pick a language from the drop-down, then **Copy** to put the snippet on the clipboard. The close button (or Ctrl+Alt+C again) hides the panel.

The snippet follows your edits as you type, including unsaved ones, and is regenerated in the background a moment after each change. The language you pick last is used for the next tab you open the panel in, for the rest of the session.

## Languages

| Option | Output |
|---|---|
| **cURL** | A `curl` command, one option per line. |
| **C# HttpClient** | `HttpClient` and `HttpRequestMessage`, printing the status and body. |
| **JavaScript fetch** | `fetch` with `await`; file bodies use `node:fs`. |
| **Python requests** | The `requests` library. |
| **Go net/http** | A complete `main` package. |
| **HTTPie** | An `http` command. |

## What goes into a snippet

**Variables** are resolved with the active environment, the collection's variables and globals, exactly as for a send. Secret values are resolved too, so a snippet can contain real secrets: review it before sharing. Dynamic variables such as `{{$guid}}` produce a fresh value each time the snippet is regenerated. `{{$prompt}}` tokens are left as written, since nothing is asked.

**Method and URL**: GraphQL requests are always `POST`. An API key sent in the query string is already in the URL.

**Headers**: the request's enabled headers. The body's default `Content-Type` is added unless you set one (see [HTTP requests](http-requests.md#body)). The default `User-Agent` is left out.

**Auth**:

| Auth | In the snippet |
|---|---|
| Basic | cURL: `-u user:password`. HTTPie: `-a user:password`. Other languages: an `Authorization: Basic …` header. |
| Digest | cURL: `--digest -u …`. HTTPie: `-A digest -a …`. Not included in the other languages. |
| Ntlm | cURL: `--ntlm -u …`. HTTPie: `-a …`. Not included in the other languages. |
| Bearer, ApiKey (header) | The header. |
| ApiKey (query) | Part of the URL. |
| OAuth2 | `Authorization: Bearer …` when an access token is stored. A token that PostFree would fetch at send time is not included. |

An `Authorization` header you set yourself wins over the auth settings, as when sending.

**Body**:

| Body type | In the snippet |
|---|---|
| `Raw`, `Json`, `GraphQL` | The text. JavaScript wraps valid JSON in `JSON.stringify(…)`; C# and Python use multi-line string literals for multi-line text. |
| `FormUrlEncoded` | Each field (`--data-urlencode` for cURL, `URLSearchParams` for fetch, and so on). |
| `FormData` | A multipart form; file parts read the file from its path, and a part's content type is kept. |
| `Binary` | The body file read from its path (`--data-binary @file` for cURL). |

## Related copy commands

| Command | Copies |
|---|---|
| **Copy as cURL** (Ctrl+Shift+C, or the menu next to **Send**) | The tab's request, including unsaved edits, as the **cURL** snippet. |
| **Copy > As cURL** (sidebar context menu) | The saved request as the **cURL** snippet. |
| **Copy as grpcurl** (Ctrl+Shift+G, gRPC requests) | The call as a `grpcurl` command. See [gRPC](grpc.md#copy-as-grpcurl). |
