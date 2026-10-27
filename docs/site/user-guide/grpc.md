# gRPC

A gRPC request calls one method of a gRPC service. PostFree discovers services either from the server (server reflection) or from `.proto` files, builds the request message from JSON, and supports all four call types: unary, server streaming, client streaming and bidirectional streaming.

## Creating a gRPC request

Use **File > New > gRPC request**, the arrow next to the toolbar's **New**, or **New > gRPC request** in a collection or folder's context menu. gRPC requests show a `gRPC` badge.

## The request line

| Control | Purpose |
|---|---|
| Address | The server address, for example `https://localhost:5001`. Without a scheme, `https://` is assumed (`http://` with Plaintext on). `{{variables}}` are resolved. |
| **Invoke** / **Open stream** | Starts the call (Ctrl+Enter). The button reads **Open stream** for client-streaming and bidirectional methods. While a call runs it becomes **Cancel** (Esc). |
| **Save** | Saves the request (Ctrl+S). |
| Copy as grpcurl | Copies the call as a `grpcurl` command line (Ctrl+Shift+G). |
| Layout | Shows the result below or beside the editor (Ctrl+Alt+L). |

## Picking a service and method

The method button below the address shows the picked `service / method` and its kind (Unary, Server stream, Client stream, Bidi stream). Click it to open the picker:

| Picker control | Action |
|---|---|
| **Search services and methods** | Filters the list (fuzzy match on `service/method`). |
| **Load from reflection** | Asks the server for its services through gRPC server reflection, and switches the request to reflection. |
| **Add .proto…** | Picks `.proto` files, adds them to the request and loads their services. |
| **Use .proto files** | Loads the services from the request's `.proto` files (shown once it has some). |

Methods are grouped under their service. The reload button next to the method button reloads from the current source. A failed load shows its reason under the picker, for example "Server reflection failed: …".

When a source loads, PostFree keeps the saved method if the schema has it, otherwise it picks the first method. The loaded schema is reused until the address, the source, Plaintext, Skip TLS verify, the `.proto` files or the import paths change.

### Server reflection

Reflection tries the `grpc.reflection.v1` service and falls back to `grpc.reflection.v1alpha`. The reflection call carries the request's metadata and auth, so servers that protect reflection work too.

### .proto files

The **Proto files** tab lists the request's `.proto` files (**Add .proto…**, remove with the row's button) and its **import paths** (**Add import path…**). Files and folders inside the workspace are stored with paths relative to the workspace root, so the workspace stays portable; others are stored as absolute paths.

Imports in the `.proto` files are resolved against the import paths, then against each file's own directory. The `google/protobuf/*` well-known types are built in. The proto files are used when server reflection is off.

## Connection options

| Option | Effect |
|---|---|
| **Plaintext** | On: HTTP/2 without TLS (h2c); an `https://` address is called over `http://`. Off: TLS. |
| **Skip TLS verify** | Accept any server certificate, for self-signed development servers. Hidden when Plaintext is on. |
| **Deadline (s)** | Deadline for unary and server-streaming calls. 0 means no deadline. |

The deadline field starts at 30, which counts as "not set": an unset deadline uses the app's **Request timeout** from Preferences (no deadline when that is 0). Any other value is used as the call's deadline. Client-streaming and bidirectional calls have no deadline.

Proxy and certificate validation settings from Preferences apply to gRPC calls, with **Skip TLS verify** overriding certificate validation for the request. See [HTTP requests](http-requests.md#request-options).

## The message

The **Message** tab holds the request message as JSON, using the protobuf JSON field names.

- **Template**: when you pick a method and the editor is empty (or still shows the previous method's template), it is filled with a skeleton of every field: enums as their first value, nested messages filled in, repeated fields with one element, maps empty, and a oneof showing its first member with a comment naming the others. **Reset to template** replaces the message with the skeleton again.
- **Completion**: Ctrl+Space suggests the field names at the caret, and enum or bool values after a key. Typing a quote also opens suggestions after the **Autocomplete delay** set in Preferences.
- **Fields**: the fields toggle shows the request type's fields, with their types, field numbers and comments, and those of the message types they reference.
- **Validation**: the message is checked 300 ms after you stop typing. Unknown fields and wrong value types are listed as `path: problem`; the call is not sent until they are fixed.
- **History**: the last 20 messages sent from this tab in this session.

`{{variables}}` in the message are resolved before validation and sending.

For unary and server-streaming methods the message must hold exactly one JSON object (an empty editor sends an empty message). For client-streaming and bidirectional methods the editor's text seeds the stream composer instead (see below).

## Metadata

The **Metadata** tab is a key-value grid of request metadata. Key suggestions include `authorization`, `x-request-id`, `x-api-key`, `grpc-timeout`, `x-correlation-id`, `user-agent`, `accept-language` and `x-tenant-id`.

- Keys are sent in lower case.
- Keys ending in `-bin` are binary metadata: write the value as base64.

The request's effective auth is added as metadata:

| Auth type | Metadata |
|---|---|
| Bearer | `authorization: Bearer <token>` |
| Basic | `authorization: Basic <base64 user:password>` |
| ApiKey | The key (lower case) with its value, whatever **Add to** says. |
| OAuth2 | `authorization: Bearer <access token>`, only when an access token is stored. |
| Digest, Ntlm | Ignored: they have no gRPC equivalent. |

The gRPC editor has no Auth tab; it uses the auth inherited from the request's folders and collection. See [Authentication](authentication.md).

## Calling

### Unary and server streaming

**Invoke** (Ctrl+Enter) validates the message, sends it and waits for the responses. Each response message appears in the timeline as it arrives.

### Client streaming and bidirectional streaming

**Open stream** (Ctrl+Enter) starts the call with no messages and copies the editor's message into a composer under the timeline. Then:

- **Send** (Ctrl+Enter) validates and sends the composer's message on the stream.
- **End stream** (Ctrl+Shift+Enter) completes the request stream; the server's responses and status follow.
- **Cancel** (Esc) cancels the call.

## The result

Above the result tabs, a status pill shows the gRPC status code by name and number (for example `OK 0`, `NOT_FOUND 5`), next to a summary such as "120 ms · 3 received" and any status detail.

| Tab | Contents |
|---|---|
| **Messages** | A timeline: `→` sent, `←` received, `●` / `✕` status notes and errors, each with time, size and a one-line preview. Expand a row for the full JSON. |
| **Headers** | Response headers. |
| **Trailers** | Trailers, available when the call ends. |

## Prompts

`{{$prompt}}` values in the address, metadata, auth, message, service and method names or proto paths are asked when you invoke, and prompts in a stream message are asked when it is sent. Secret answers are masked in the timeline. See [Dynamic variables](dynamic-variables.md#prompt).

## Copy as grpcurl

Ctrl+Shift+G copies a `grpcurl` command for the call, with variables resolved and auth folded into `-H` metadata. It includes `-plaintext` or `-insecure` as configured, `-max-time` for the deadline, and `-import-path` / `-proto` arguments when the request uses `.proto` files instead of reflection.

## What is saved

Saving stores the address, service, method, the reflection / proto choice, `.proto` files, import paths, message, Plaintext, Skip TLS verify, deadline, metadata and the **Settings** tab's description. Scripts don't run for gRPC requests.
