# Mock servers

A mock server answers HTTP requests with the example responses saved on a collection's requests. Use it to develop a client before the real API exists, or to test against fixed responses.

PostFree has two kinds:

- The **local mock server** in the desktop app, described on this page. It runs on your machine at `http://localhost:<port>/` while the workspace is open.
- **Hosted mocks**, served by the collaboration server for workspaces stored there. See [Mocks and monitors](../server/mocks-and-monitors.md).

Both use the same matching rules, described [below](#how-requests-are-matched).

## Examples

A mock serves the **examples** of the collection's requests. Each example has a name, a status code, headers and a body. To create them:

- In a request tab's **Examples** tab, use **New example**, or **Save current response as example** after sending.
- In the response pane, More actions > **Save as example**.
- Importing a Postman collection keeps its saved responses as examples (see [Import and export](import-export.md)).

Save the request so the mock sees the example: the mock serves the saved collection, not unsaved edits in open tabs.

## Starting and stopping

Open the **Mock server** dialog from:

- Workspace > **Mocks…**
- The **Mocks** button in the toolbar
- **Mock server…** on a collection's or folder's context menu in the sidebar

| Field | Description |
| --- | --- |
| Collection | The collection to serve. |
| Port | Default `4010`. |

**Start** starts the server; the dialog then shows `Serving "<collection>"` and the base URL (`http://localhost:4010/`) with a copy button. **Stop** stops it. Collection and port can't be changed while it runs.

The server keeps running after you close the dialog, until you stop it, delete the served collection, or close the workspace. While it runs, the toolbar's **Mocks** button shows a dot and the port, and its tooltip names the collection and URL.

The server listens on `localhost` only, so it is not reachable from other machines. If the port is in use, starting fails with "Could not start the mock server on port …" and the reason.

Changes to the served collection take effect on the next request: saving a request, a sync or a pull rebuilds the routes at once, without restarting.

## How requests are matched

Every request in the collection (including those in folders) that has at least one example is a route. Its path is taken from the request URL:

- The scheme and host are dropped, and so is anything before the first `/` (such as `{{baseUrl}}`). The query string and fragment are ignored.
- The path is split into segments at `/`. A segment that starts with `:` (like `:id`) or is entirely a variable (like `{{userId}}`) is a parameter and matches any value.

| Request URL | Route path | Matches |
| --- | --- | --- |
| `{{baseUrl}}/users/:id` | `/users/:id` | `/users/42`, `/USERS/abc` |
| `https://api.example.com/users/{{userId}}/posts` | `/users/{{userId}}/posts` | `/users/7/posts` |
| `{{baseUrl}}/health?full=1` | `/health` | `/health`, `/health?x=1` |

An incoming request matches a route when it has the same number of segments and every literal segment is equal, ignoring case (segments are URL-decoded first). The incoming query string and request body are not looked at for matching; an example can still echo them (see [The response](#the-response)).

Among all examples of all matching routes, the mock picks the best one by these rules, in order:

1. An example whose request has the same method (case-insensitive) beats one with a different method.
2. A route with more literal (non-parameter) segments beats one with fewer, so `/users/me` wins over `/users/:id`.
3. An example with a 2xx status beats one without.
4. On a full tie, the first one wins: requests in collection order (a folder's requests, then its subfolders), examples in the order they are listed on the request.

A request with a different method is still served when nothing with the right method matches the path.

### Choosing an example

Two request headers narrow the choice before ranking:

| Header | Effect |
| --- | --- |
| `x-mock-response-name` | Only examples with this name (case-insensitive). |
| `x-mock-response-code` | Only examples with this status code. |

```bash
curl -H "x-mock-response-code: 404" http://localhost:4010/users/42
```

### The response

- Status: the example's status code.
- Headers: the example's enabled headers. `Content-Length`, `Transfer-Encoding`, `Connection` and `Keep-Alive` are not copied; the server sets the length itself.
- Body: the example's body.

Collection variables and dynamic variables (such as `{{$guid}}` or `{{$randomInt 1 10}}`) in the body and header values are resolved for every response, so each call can return fresh values. Environment variables are not used, because a mock isn't tied to an environment.

Then `{{request.…}}` placeholders are replaced with values from the incoming request:

| Placeholder | Value |
| --- | --- |
| `{{request.method}}` | The method, such as `POST`. |
| `{{request.path}}` | The path without the query string, such as `/users/42`. |
| `{{request.path.id}}` | The segment matched by the route's `:id` or `{{id}}` parameter. |
| `{{request.query.page}}` | The query parameter `page` (URL-decoded; the first one when repeated). |
| `{{request.header.X-Tenant}}` | A request header (the name is case-insensitive). |
| `{{request.body}}` | The whole request body, as sent. |
| `{{request.body.user.tags[0]}}` | A value in a JSON request body. Dots and `[n]` index into objects and arrays (`items.0.id` works too). |

A value that isn't there (a missing parameter, header or key, a body that isn't JSON) is empty. In an example whose `Content-Type` contains `json`, text values are JSON-escaped, so write the quotes around them: `"name": "{{request.body.name}}"`. A JSON object, array, number or boolean from the body goes in as JSON, without quotes: `"tags": {{request.body.tags}}`.

```json
{
  "id": "{{request.path.id}}",
  "name": "{{request.body.name}}",
  "tags": {{request.body.tags}},
  "createdAt": "{{$isoTimestamp}}"
}
```

Request values are put in last and never resolved again, so a request that sends `{{someVariable}}` gets that text back, not the collection variable's value.

When nothing matches, the mock returns `404` with a JSON body:

```json
{"error":"No mock example matches GET /users/42."}
```
