# WebSocket

A WebSocket request opens a connection, lets you send text messages and logs everything sent and received.

## Creating a WebSocket request

Use **File > New > WebSocket**, the arrow next to the toolbar's **New**, or **New > WebSocket request** in a collection or folder's context menu. WebSocket requests show a `WS` badge.

## Connecting

Enter a `ws://` or `wss://` URL (for example `ws://localhost:8080/socket`); `{{variables}}` are resolved when you connect. Then click **Connect** or press Ctrl+Enter.

While connecting, **Cancel** (Esc) aborts the attempt. Once connected, **Disconnect** closes the connection normally. The state (Disconnected, Connecting…, Connected) shows next to the **Messages** heading.

The handshake uses:

- the enabled rows of the **Headers** tab,
- the subprotocols from **Settings**,
- the request's effective auth (see below),
- the app's proxy and certificate settings from Preferences (see [HTTP requests](http-requests.md#request-options)).

Closing the tab closes the connection.

## Sending messages

The **Message** tab has a composer (a JSON-highlighted editor, though any text can be sent). Press **Send** or Ctrl+Enter while connected to send the composer's text as a text message, with `{{variables}}` resolved at send time.

- **Recently sent** (the history button) lists the last 20 messages sent from this tab in this session; pick one to put it back in the composer.
- **Save message** adds the composer's text to **Saved messages**. Saved messages are stored with the request.
- Each saved message has **Send** (send it as is), **Load into composer** and **Remove**.

The composer's own text is not saved with the request; use **Save message** to keep it.

## The message log

The **Messages** pane lists one line per event, with a timestamp (`HH:mm:ss.fff`):

| Marker | Meaning |
|---|---|
| `●` | Connected, with the URL. |
| `→` | A message you sent. |
| `←` | A message received. Binary messages are shown as `[binary N bytes]` followed by the base64 data. |
| `✕` | The connection closed, with the close status and reason. |
| `!` | An error, or a cancelled connect. |

The log is kept for the tab while it is open. Toggle the log below or beside the editor with Ctrl+Alt+L.

## Headers and settings

| Tab | Contents |
|---|---|
| **Headers** | Handshake headers, as a key-value grid. |
| **Settings** | **Subprotocols (comma-separated)**, for example `graphql-ws, chat`, and a **Description**. |

## Authentication

The WebSocket editor has no Auth tab: the handshake uses the request's effective auth, normally inherited from its folder or collection (see [Authentication](authentication.md)).

| Auth type | Applied to the handshake as |
|---|---|
| Basic, Bearer | An `Authorization` header. |
| ApiKey | A header, or a query parameter added to the URL when **Add to** is `query`. |
| OAuth2 | `Authorization: Bearer <token>` with the stored **Access token** only. No token is fetched on connect; use **Get new access token** in the folder or collection's Auth tab first. |
| Digest, Ntlm | The username, password (and domain) as connection credentials. |

## Prompts

`{{$prompt}}` values in the URL, headers, auth, subprotocols or saved messages are asked when you connect, and prompts in a message are asked when that message is sent. Secret answers are masked in the log. See [Dynamic variables](dynamic-variables.md#prompt).

## What is saved

Saving a WebSocket request (Ctrl+S) stores its URL, headers, subprotocols, saved messages and description. Scripts don't run for WebSocket requests, and the workspace cookie jar is not used for the handshake.
