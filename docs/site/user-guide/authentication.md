# Authentication

Auth is set on the **Auth** tab of an HTTP or GraphQL request (Ctrl+Alt+4), and on the **Auth** tab of a collection's or folder's settings. Every field accepts `{{variables}}` (and `{{$prompt}}`), resolved when the request is sent, so tokens and passwords can live in an environment, ideally as secrets (see [Variables and environments](variables.md#secrets)).

Password and client-secret fields are masked, with a reveal button. **Preferences > General > Reveal passwords** shows them in clear.

## Auth types

| Type | Fields |
|---|---|
| `Inherit` | None. Uses the auth of the nearest folder or collection above that sets one. |
| `None` | None. Sends no auth, and stops inheritance. |
| `Basic` | **Username**, **Password** |
| `Bearer token` | **Token** |
| `API key` | **Key**, **Value**, **Add to** (`header` or `query`) |
| `Digest` | **Username**, **Password** |
| `NTLM` | **Username**, **Password**, **Domain** |
| `OAuth 2.0` | **Grant type**, **Auth URL**, **Access token URL**, **Client ID**, **Client secret**, **Scope**, **Callback URL**, **Access token**, and a **Get new access token** button |

New requests, folders and collections start with `Inherit`.

## Inheritance

When a request is sent, PostFree walks up from the request through its folders to the collection and uses the first auth that isn't `Inherit`. If nothing sets one, the request is sent without auth.

With `Inherit` selected, the Auth tab says where the auth comes from, for example "Using Bearer auth from "Users"." or "No auth is set on any parent, so this request is sent without auth."

Setting auth on a collection is the usual way to authenticate every request in it. Use `None` on a folder or request to opt it out.

## How each type is applied

These rules apply to HTTP and GraphQL requests. WebSocket and gRPC requests have no Auth tab and use the inherited auth; see [WebSocket](websocket.md#authentication) and [gRPC](grpc.md#metadata) for how they apply it.

### Basic

Adds `Authorization: Basic <base64 of username:password>` (UTF-8).

### Bearer

Adds `Authorization: Bearer <token>`.

### ApiKey

With **Add to** set to `header` (or left empty), adds a header named **Key** with **Value**. With `query`, appends `key=value` (both URL-encoded) to the URL's query string, before any `#fragment`. Nothing is added when **Key** is empty.

### Digest and NTLM

The username, password (and domain for NTLM) are given to the HTTP stack as credentials for the request's host, which answers the server's `Digest` or `NTLM` challenge. Each send with these types uses a fresh connection.

### OAuth2

The token sent as `Authorization: Bearer <access token>` is, in order:

1. The **Access token** field, when it has a value. Something you type there (or a `{{variable}}`) is a deliberate choice: it is saved with the request or folder like any other field, and therefore goes into the workspace files and git. To keep a hand-made token out of the shared files, store it in a secret environment variable and reference it as `{{accessToken}}`.
2. Else the token fetched with **Get new access token** and stored on this device, until 30 seconds before it expires.
3. Else, or once that token has expired, a token fetched before sending, as below.

When a token has to be fetched, PostFree fetches it from the **Access token URL** before sending, then sends it as a Bearer token. The token request is a form POST with `grant_type`, `client_id`, `client_secret` (when set) and `scope` (when set), and expects a JSON response with `access_token` (and optionally `expires_in`).

| Grant type | How the token is obtained |
|---|---|
| `client_credentials` (also used when **Grant type** is empty) | Directly from the token URL with the client credentials. |
| `password` | Adds **Username** and **Password** to the token request. |
| `authorization_code` | Opens the **Auth URL** in your browser with PKCE (S256) and a random `state`. PostFree listens on the **Callback URL** for the redirect; when that is empty it uses `http://127.0.0.1:<free port>/callback`. After you sign in the browser shows "Signed in. You can close this window.", and PostFree exchanges the code for a token. |

Tokens fetched before sending are cached in memory for the open workspace, per token URL, client ID and scope, until 30 seconds before they expire (`expires_in`, or one hour when the response has none). The cache is not saved: closing the workspace or the app clears it.

**Get new access token** always requests a new token, with the current (even unsaved) settings; **Cancel** stops a running fetch. The token is stored on this device only, in the workspace's `.postfree/state.json`, encrypted like secret variables (see [Local state](../workspace-format/local-state.md#statejson)). It is never written to the request or folder file, so it is never committed, pushed or synced to the server. Below the button the editor shows "Token stored on this device, fetched 10:42, expires in 55 min.", with buttons to copy the token and to **Clear** it. A token fetched on a folder or collection is used by every request that inherits its auth.

Older versions put fetched tokens in the **Access token** field. Files are not rewritten when opened: such a token keeps being used until you click **Get new access token**, which stores the new token on this device and empties the field (a `{{variable}}` there is kept). Save the request or folder to remove the old token from the file. It stays in the git history, so revoke it if the repository is shared.

Errors such as "Token request failed (401): …" or "OAuth2 state mismatch." are shown as the request's error.

## Precedence with headers

The auth header is only added when the request doesn't already have a header with that name, so an explicit `Authorization` header in the **Headers** tab wins over the auth settings.

## Code snippets and cURL

Generated code and **Copy as cURL** include the auth as it would be sent. See [Code snippets](code-snippets.md) for the details per language.
