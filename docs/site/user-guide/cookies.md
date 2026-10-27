# Cookies

Each workspace has its own cookie jar. Cookies that responses set are stored in it and sent back automatically on later requests to matching URLs, as a browser would.

## How the jar works

- **Receiving**: `Set-Cookie` headers in responses add or update cookies in the jar.
- **Sending**: every HTTP and GraphQL request gets a `Cookie` header with the jar's cookies that match its domain, path and scheme (secure cookies only over HTTPS). OAuth2 token requests use the same jar.
- **Expiry**: expired cookies are dropped. Cookies without an expiry date ("session" cookies) are kept too, including across restarts, until you delete them.
- **Scope**: the jar belongs to the open workspace. Switching workspace switches jars.

WebSocket handshakes and gRPC calls don't use the workspace cookie jar.

## Where cookies are stored

The jar is saved to the workspace's `.postfree/cookies.json`, which is git-ignored: cookies are never committed or synced to a server. For each cookie the file keeps its name, value, domain, path, expiry, and Secure and HttpOnly flags.

The jar is loaded when the workspace opens and saved after every HTTP or GraphQL send, after a collection run, and after every change in the cookie manager. If `cookies.json` can't be read when the workspace opens, it is renamed to `cookies.json.bak`, the workspace opens with an empty jar, and a notice says so.

See [Local state](../workspace-format/local-state.md) for the other files in `.postfree/`.

## The cookie manager

Open it with **Workspace > Cookies…**, the **Cookies** button in the toolbar (in the **More** menu on a narrow window), or the command palette.

The **Cookies** window lists the workspace's cookies with these columns:

| Column | Meaning |
|---|---|
| **Domain** | The domain the cookie belongs to. |
| **Path** | The path it applies to. |
| **Name** | The cookie's name. |
| **Value** | Its value. |
| **Expires** | The expiry date and time, or `Session` when it has none. |
| **Secure** | Sent only over HTTPS. |
| **HttpOnly** | Marked HttpOnly by the server. |

- The delete button on a row deletes that cookie.
- **Clear all** deletes every cookie in the jar.
- **Close** closes the window.

Changes are saved immediately. The manager lists and deletes cookies; it has no way to add or edit one.

With no cookies, the window says "No cookies stored for this workspace. Cookies that responses set show up here."

## Clearing cookies from Preferences

**Preferences > Data**, under **Open workspace**, has **Cookies > Clear…**, which asks for confirmation and then deletes every cookie stored for the open workspace. See [Preferences](preferences.md).
