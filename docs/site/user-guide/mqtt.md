# MQTT

An MQTT request connects to a broker, subscribes to topics and publishes messages, with every message shown live in a log. Use it to test IoT devices, brokers such as Mosquitto, EMQX or HiveMQ, and services that talk MQTT.

## Creating an MQTT request

Use **File > New > MQTT**, the arrow next to the toolbar's **New**, or **New > MQTT connection** in a collection or folder's context menu. MQTT requests show an `MQTT` badge and can be filtered with **MQTT** in the sidebar's filter menu.

## Connecting

Enter the broker URL and click **Connect** or press Ctrl+Enter. While connecting, **Cancel** (Esc) aborts the attempt; once connected, **Disconnect** closes the connection cleanly. The state (Disconnected, Connecting…, Connected, Reconnecting…) shows next to the **Messages** heading. Closing the tab disconnects.

| URL | Transport | Default port |
|---|---|---|
| `mqtt://host:port` | TCP | 1883 |
| `mqtts://host:port` | TCP with TLS | 8883 |
| `ws://host:port/path` | MQTT over WebSocket | the URL's |
| `wss://host:port/path` | MQTT over secure WebSocket | the URL's |

A URL without a scheme is treated as `mqtt://`. For WebSocket, include the broker's path, often `/mqtt`.

**Username and password** come from the **Auth** tab: choose **Basic Auth** (or inherit it from the folder or collection). They follow the usual rules for auth values: `{{variables}}` work, so a password can live in a secret environment variable, and they are left out of exports unless you include secrets. Other auth types are not used by MQTT.

The **Settings** tab holds the connection options:

| Setting | |
|---|---|
| Protocol version | `5.0` (default) or `3.1.1`. |
| Client ID | Empty: a new random ID (`postfree-…`) on every connect. |
| Clean start | On (default): a new session. Off: resume the broker's session for this client ID, with its subscriptions and queued messages. In 3.1.1 this is the clean session flag. |
| Keep alive | Ping interval in seconds (60 by default); 0 turns it off. |
| Reconnect automatically | See [Reconnecting](#reconnecting). |
| Connect timeout | Milliseconds; empty uses the request timeout from Preferences, or 10 seconds when there is none. |
| Verify SSL certificates | For `mqtts://` and `wss://`. **Off** accepts any broker certificate (development only). **Default** follows Preferences. |
| Last will | A topic, payload, QoS and retain flag the broker publishes if the connection drops without a clean disconnect. An empty topic means no will. |

MQTT over WebSocket uses the manual proxy from **Preferences > Proxy** when one is set, honouring its bypass list.

## Subscriptions

The **Subscriptions** tab lists topic filters, each with a maximum QoS (0, 1 or 2) and an enabled check box. `+` matches one topic level and `#` the rest, as in `sensors/+/temperature` or `home/#`. **Add subscription** adds a row prefilled with the composer's topic.

The enabled rows are subscribed when you connect. While connected, change the list and click **Apply**: PostFree unsubscribes from filters you removed or disabled and subscribes to new ones (or ones with a changed QoS). Each change appears in the log, with the QoS the broker granted; a refused filter is noted too.

## Publishing

The **Publish** tab is the composer: a topic, the payload (text, sent as UTF-8; JSON is highlighted), the QoS and the **Retain** flag. Click **Publish** or press Ctrl+Enter while connected. With QoS 1 or 2, the publish completes once the broker acknowledges it.

With MQTT 5, **MQTT 5 properties** adds a content type and user properties (name and value pairs, each with its own check box). Under 3.1.1 they are not sent.

## The message log

Each row shows the time (`HH:mm:ss.fff`), an arrow (↑ published, ↓ received), the topic, the QoS, a `retained` badge for retained messages and the start of the payload. Rows in grey are notes: connected, subscribed, refused, reconnecting, disconnected.

- Select a message to see its topic, its MQTT 5 properties (content type, response topic, user properties) and the payload, pretty-printed and highlighted when it is JSON.
- A payload that isn't UTF-8 text is shown as hex (the first 64 KB), with a `[binary N bytes]` preview.
- **Filter** shows only the messages whose topic or payload contains the text (case-insensitive). The count shows `3 of 120` while filtered.
- **Copy** copies the selected payload. **Clear** empties the log.
- The log follows the newest message while it is scrolled to the end; scroll up to read and it stays put.

The log keeps the newest 10,000 entries while the tab is open, and stays responsive under floods of messages: they reach the list in batches. Toggle it below or beside the editor with Ctrl+Alt+L.

## Reconnecting

With **Reconnect automatically** on, a dropped connection is retried after about 1 second, then 2, 4, 8 and so on up to 30 seconds between attempts, each delay varied by up to 25% so many clients don't retry in step. After reconnecting, PostFree subscribes to the current subscriptions again. Retries stop when you disconnect, when you switch the setting off, or when the broker refuses the connection (wrong credentials, client ID rejected, banned), since retrying wouldn't help.

With it off, the session ends when the connection drops. The setting applies to an open connection at once.

## Variables and prompts

`{{variables}}` are resolved in every field: URL, client ID, username and password, subscription filters, the last will, and the composer's topic, payload, content type and user properties. The connect fields resolve when you connect; the composer and the subscriptions resolve when you publish or apply them.

`{{$prompt}}` values are asked at the same moments. Secret answers are masked in the log. See [Dynamic variables](dynamic-variables.md#prompt).

## What is saved

Saving an MQTT request (Ctrl+S) stores its broker URL, auth, settings, last will, subscriptions, the composer and the description, in an `mqtt` object in the request file. Scripts don't run for MQTT requests, the collection runner and monitors skip them, and Postman and Insomnia exports leave them out (those formats have no MQTT requests); a PostFree workspace export keeps them.
