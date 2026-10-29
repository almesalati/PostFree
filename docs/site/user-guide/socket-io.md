# Socket.IO

A Socket.IO request connects to a [Socket.IO](https://socket.io) server, joins a namespace, and lets you emit events and watch the server's events and acknowledgements arrive live. It speaks the Socket.IO protocol itself, so you don't need a raw [WebSocket](websocket.md) request and hand-written `42["event",…]` frames.

## Creating a Socket.IO request

Use **File > New > Socket.IO**, the arrow next to the toolbar's **New**, or **New > Socket.IO request** in a collection or folder's context menu. Socket.IO requests show a `SIO` badge and can be filtered with **Socket.IO** in the sidebar's filter menu.

## Connecting

Enter the server URL: `http://`, `https://`, `ws://` or `wss://`, for example `http://localhost:3000`. A path in the URL is the namespace, as with the official client's `io("https://example.com/admin")`. Then click **Connect** or press Ctrl+Enter.

While connecting, **Cancel** (Esc) aborts the attempt. Once connected, **Disconnect** leaves the namespace and closes the connection. The state (Disconnected, Connecting…, Connected, Reconnecting…) shows next to the **Events** heading. Closing the tab closes the connection.

The tabs set up the handshake:

| Tab | What it does |
|---|---|
| **Message** | The event to emit (see below). |
| **Params** | Query parameters added to the handshake URL. The server reads them as `socket.handshake.query`. |
| **Headers** | Headers of the handshake request, such as `Origin` or a custom token header. |
| **Auth** | Basic, Bearer, API key (header or query) or OAuth2 authorization of the handshake request. |
| **Events** | Which received events the log shows (see below). |
| **Settings** | Namespace, handshake path, server version, auth payload, reconnect and description. |

The handshake goes through the same client as HTTP requests: the workspace cookie jar (cookies are sent, and cookies the server sets are kept), the proxy and certificate settings from Preferences. `{{variables}}` in the URL, params, headers, auth and settings are resolved when you connect.

### Settings

- **Namespace**: the namespace to join, such as `/admin`. Empty: the URL's path, or `/`.
- **Handshake path**: the server's `path` option, `/socket.io` by default.
- **Server version**: **v3 / v4** (Engine.IO 4, the default) or **v2** (Engine.IO 3). With v2 the client sends the heartbeat pings; with v3 and v4 the server does and PostFree answers them.
- **Auth payload (JSON)**: an object sent with the namespace connect, which the server reads as `socket.handshake.auth`, for example `{"token": "{{token}}"}`. v3 and v4 servers only; a v2 server reads the query instead.
- **Reconnect automatically**: see [Reconnecting](#reconnecting).

If the server refuses the namespace (a `connect_error`, such as an auth middleware calling `next(new Error("Not authorized"))`), the connect fails with the server's message.

## Emitting events

On the **Message** tab, enter the **Event** name and add one argument for each value the server's handler takes. Each argument is either:

- **JSON**: sent as written, so `{"text": "hi"}` is an object, `42` a number and `"hi"` a string. Invalid JSON is reported in the log and nothing is sent.
- **Text**: sent as a string, whatever it contains.

Click **Emit** or press Ctrl+Enter while connected. `{{variables}}` and `{{$prompt}}` values in the event name and arguments are resolved when you emit.

Tick **With ack** to ask the server for an acknowledgement. The sent row carries an ack ID (`#0`), and the server's answer appears as an `ack` row with the same ID and the arguments the server passed to its callback.

When the server emits an event and asks for an acknowledgement, the row carries the ack ID and PostFree answers at once with an empty ack, shown as a sent `ack` row.

## The message log

Each row shows an arrow for sent or received, the time (`HH:mm:ss.fff`), the event name (or `ack`), the ack ID when there is one, and the arguments as a JSON array. Rows in grey are connection notes: connected, reconnecting, reconnected, disconnected, errors.

- Select a row to see its arguments below the list, pretty-printed and highlighted.
- **Filter** shows only the rows whose event, ack ID or arguments contain the text (case-insensitive). The count shows `3 of 120` while filtered.
- **Copy** copies the selected row's arguments. **Clear** empties the log.
- The log follows the newest row while it is scrolled to the end; scroll up to read and it stays put.

The log keeps the newest 10,000 entries for the tab while it is open; a fast stream of events reaches it in batches, so the app stays responsive. Toggle it below or beside the editor with Ctrl+Alt+L.

Binary attachments the server sends with an event are shown in place as `"[binary 3 bytes] AQID"` (the length and the bytes in base64).

## Choosing which events to show

Socket.IO delivers every event the server emits to the client, so listening is a filter on the log. On the **Events** tab:

- **Show all events** (on by default) logs everything.
- Turn it off and add listeners, one event name each, to log only those events. Untick a listener to hide its event without removing it.

Sent events and the acks you receive always show. Events received while hidden are not kept, so turn a listener on before the events you want arrive.

## Reconnecting

With **Reconnect automatically** on (the default), a dropped connection is followed by reconnect attempts after 1 second, doubling up to 5 seconds, each with up to 50 % random jitter, as the official client does. Each attempt joins the namespace again with the same auth payload. Reconnects repeat until one succeeds or you disconnect.

There is no reconnect when the server disconnects the client (`socket.disconnect()` on the server) or refuses the namespace, as with the official client. The setting is saved with the request and applies to an open connection at once.

## Limits

- Only the WebSocket transport is used: there is no HTTP long-polling fallback, so a server must allow the `websocket` transport.
- Binary attachments are shown but can't be sent: arguments are JSON or text.
- The server's ack requests are answered with an empty ack.
- Digest and NTLM authorization are not offered to the handshake; use a header, a query parameter or the auth payload.

## What is saved

Saving a Socket.IO request (Ctrl+S) stores its URL, params, headers, auth, settings, listeners, the composer's event, arguments and **With ack**, and the description. Scripts don't run for Socket.IO requests, and they have no examples. The collection runner and monitors skip them, and the exports that carry HTTP requests only (OpenAPI, HAR, HTTP file, cURL script) leave them out.
