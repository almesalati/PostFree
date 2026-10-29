# Server-sent events

A server-sent events (SSE) request opens a `text/event-stream` response and lists each event as it arrives, as a browser's `EventSource` would. Use it for live feeds, progress streams and streaming APIs.

## Creating an SSE request

Use **File > New > Server-sent events (SSE)**, the arrow next to the toolbar's **New**, or **New > SSE stream** in a collection or folder's context menu. SSE requests show an `SSE` badge and can be filtered with **SSE** in the sidebar's filter menu.

## Connecting

An SSE request is edited like an [HTTP request](http-requests.md): method (`GET` by default; `POST` with a body works too), URL with **Params**, **Headers**, **Body**, **Auth** and **Settings**. `{{variables}}` are resolved when you connect. Then click **Connect** or press Ctrl+Enter.

While connecting, **Cancel** (Esc) aborts the attempt. Once connected, **Disconnect** closes the stream. The state (Disconnected, Connecting…, Connected, Reconnecting…) shows next to the **Events** heading. Closing the tab closes the stream.

The request is sent like an HTTP request, with the workspace cookie jar, the proxy and certificate settings from Preferences and the request's own **Settings**, plus:

- `Accept: text/event-stream` and `Cache-Control: no-cache`, unless the request sets those headers itself,
- `Last-Event-ID` when reconnecting (see below).

The request timeout covers connecting only: once the response headers arrive, the stream stays open as long as the server keeps it open.

The server must answer `200` with `Content-Type: text/event-stream`. Any other status or content type ends the session with a note, such as `HTTP 401 Unauthorized: not an event stream.`

## The event list

Each row shows the time (`HH:mm:ss.fff`), the event type (`message` unless the server sent an `event:` field), the last event ID (`#42`) and the first line of the data. Rows in grey are connection notes: connected, stream ended, reconnecting, reconnected, disconnected.

- Select an event to see its data below the list, pretty-printed and highlighted when it is JSON.
- **Filter** shows only the events whose type, ID or data contains the text (case-insensitive). The count shows `3 of 120` while filtered.
- **Copy** copies the selected event's data. **Clear** empties the list.
- The list follows the newest event while it is scrolled to the end; scroll up to read and it stays put.

The list keeps the newest 10,000 entries for the tab while it is open. Toggle it below or beside the editor with Ctrl+Alt+L.

## How the stream is read

PostFree parses the stream as the HTML standard specifies:

| Line | Effect |
|---|---|
| `data: text` | Adds a line to the event's data. Several `data:` lines are joined with line breaks. |
| `event: name` | Sets the event type. |
| `id: value` | Sets the last event ID, which the event and later events carry. An `id` containing a NUL character is ignored. |
| `retry: 5000` | Sets the reconnection delay in milliseconds (digits only). |
| `: text` | A comment, such as a keep-alive. Ignored. |
| An empty line | Dispatches the event. An event without data only updates the last event ID. |

Lines may end with CRLF, LF or CR, one leading byte order mark is skipped, and the space after the colon is optional. An event cut off by the end of the stream, before its empty line, is dropped.

## Reconnecting

With **Reconnect automatically** on (Settings tab, **Event stream**, on by default), a stream that ends or a network error is followed by a reconnect. The reconnect request carries `Last-Event-ID` with the last event ID, so the server can resume where it left off. Reconnects repeat until one succeeds, you disconnect, or the server answers with something other than an event stream.

Each failed attempt doubles the wait before the next one. The wait starts at the server's `retry` delay (3 seconds if it sent none) and grows up to 60 seconds; a server `retry` longer than that is kept. Each wait is a random part of that limit, so many clients dropped at once don't all come back at the same moment. A reconnect that opens the stream starts the count again, and a new `retry` from the server changes the starting delay. The event list shows when the next attempt is due, for example "Reconnecting in 12 s (attempt 4)…". **Disconnect** stops at once, also during a wait.

With it off, the session ends when the stream ends. The setting is saved with the request and applies to an open stream at once.

## Prompts

`{{$prompt}}` values in the URL, headers, body or auth are asked when you connect. Secret answers are masked in the event list. See [Dynamic variables](dynamic-variables.md#prompt).

## What is saved

Saving an SSE request (Ctrl+S) stores its method, URL, headers, body, auth, settings and description. Scripts don't run for SSE requests, and they have no examples. The collection runner and monitors skip them. Code snippets and **Copy as cURL** produce the equivalent HTTP request with the `Accept: text/event-stream` header. Exports that carry HTTP requests (OpenAPI, HAR, HTTP file, cURL script, Postman, Insomnia) include SSE requests as plain HTTP requests.
