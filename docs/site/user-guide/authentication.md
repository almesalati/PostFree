# Authentication

Auth is set on the **Auth** tab of an HTTP or GraphQL request (Ctrl+Alt+4), and on the **Auth** tab of a collection's or folder's settings. Every field accepts `{{variables}}` (and `{{$prompt}}`), resolved when the request is sent, so tokens and passwords can live in an environment, ideally as secrets (see [Variables and environments](variables.md#secrets)).

Password and client-secret fields are masked, with a reveal button. **Preferences > General > Reveal passwords** shows them in clear.

## Auth types

| Type | Fields |
|---|---|
| `Inherit` | None. Uses the auth of the nearest folder or collection above that sets one. |
| `None` | None. Sends no auth, and stops inheritance. |
| `Basic` | **Username**, **Password** |
| `Bearer` | **Token** |
| `ApiKey` | **Key**, **Value**, **Add to** (`header` or `query`) |
| `Digest` | **Username**, **Password** |
| `Ntlm` | **Username**, **Password**, **Domain** |
| `OAuth2` | **Grant type**, **Auth URL**, **Access token URL**, **Client ID**, **Client secret**, **Scope**, **Callback URL**, **Access token**, and a **Get new access token** button |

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

If the **Access token** field has a value, it is sent as `Authorization: Bearer <access token>` and nothing is fetched.

If it is empty, PostFree fetches a token from the **Access token URL** before sending, then sends it as a Bearer token. The token request is a form POST with `grant_type`, `client_id`, `client_secret` (when set) and `scope` (when set), and expects a JSON response with `access_token` (and optionally `expires_in`).

| Grant type | How the token is obtained |
|---|---|
| `client_credentials` (also used when **Grant type** is empty) | Directly from the token URL with the client credentials. |
| `password` | Adds **Username** and **Password** to the token request. |
| `authorization_code` | Opens the **Auth URL** in your browser with PKCE (S256) and a random `state`. PostFree listens on the **Callback URL** for the redirect; when that is empty it uses `http://127.0.0.1:<free port>/callback`. After you sign in the browser shows "Signed in. You can close this window.", and PostFree exchanges the code for a token. |

Fetched tokens are cached in memory for the open workspace, per token URL, client ID and scope, until 30 seconds before they expire (`expires_in`, or one hour when the response has none). The cache is not saved: closing the workspace or the app clears it.

**Get new access token** fetches a token with the current (even unsaved) settings and puts it in the **Access token** field; **Cancel** stops a running fetch. A token in that field is saved with the request or folder like any other field, and therefore goes into the workspace files and git. To keep it out of the shared files, store it in a secret environment variable and reference it as `{{accessToken}}` instead.

Errors such as "Token request failed (401): …" or "OAuth2 state mismatch." are shown as the request's error.

## Precedence with headers

The auth header is only added when the request doesn't already have a header with that name, so an explicit `Authorization` header in the **Headers** tab wins over the auth settings.

## Code snippets and cURL

Generated code and **Copy as cURL** include the auth as it would be sent. See [Code snippets](code-snippets.md) for the details per language.
