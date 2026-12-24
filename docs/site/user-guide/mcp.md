# MCP server

PostFree can run a [Model Context Protocol](https://modelcontextprotocol.io) server, so MCP clients on your computer (editors and other tools that speak MCP) can work with the workspace open in the app: read its requests, environments and responses, create requests, send them, run collections, and, if you allow it, edit the workspace.

The server is part of the running app. It works on the open workspace through the app itself: a request it sends opens in a tab, as if you had pressed **Send**, and a request it creates appears in the sidebar and is committed like any other change.

## Turning it on

1. Open **Preferences > General > MCP server**.
2. Turn on **Allow MCP clients**. The hint under **Port** shows `Listening on http://localhost:47615/mcp/` (or why it could not start, such as a port in use).
3. Click **Copy** next to **Client configuration** and paste the entry into your MCP client's config file:

```json
{
  "mcpServers": {
    "postfree": {
      "type": "http",
      "url": "http://localhost:47615/mcp/",
      "headers": { "Authorization": "Bearer <token>" }
    }
  }
}
```

4. To let clients change the workspace too, turn on **Full access**. See [Full access](#full-access).

![The MCP server card in Preferences](../images/user-guide/mcp-server.png)

The server starts with the app whenever the setting is on. Clients that take a command line instead of a config file need the same URL and `Authorization` header.

## Tools

| Tool | What it does |
| --- | --- |
| `get_workspace` | The open workspace: collections, active environment, the request you are looking at, and whether edits are allowed. With full access, also its database connections. |
| `list_requests` | Collections, folders and requests, one per line: id, method (or kind), path and URL. An optional `query` keeps only matching lines. |
| `get_request` | A saved request, folder or collection as JSON, with auth and scripts. |
| `list_environments` | Environments and their variables with current values. Secret values are hidden. The active one is marked. |
| `get_response` | An earlier response from the request's [history](response-history.md), without sending anything. |
| `generate_code` | A [code snippet](code-snippets.md) for a saved request, with `{{variables}}` left as they are. |
| `send_request` | Sends a saved HTTP or GraphQL request with the active environment, or the one named in `environment`. Scripts run, and history, cookies and variable changes are kept as for **Send**. Returns the status, time, headers, test results, console output and body. If the request's tab has unsaved edits, those are sent. |
| `http_request` | Sends a one-off request without saving it or opening a tab. `{{variables}}` resolve. |
| `run_collection` | Runs a collection or folder with its scripts, optionally several times or once per row of `data`, and returns each result with its failed tests. |
| `create_request`, `create_folder` | Creates a request, a folder or a collection. |

`send_request`, `http_request` and `get_response` take a `filter`, a [JSONPath](responses.md) into a JSON body, so a client can read the part it needs. Text is cut off after 100,000 characters, and binary bodies are summarized.

[Plugins](plugins.md) can add tools of their own. They are listed under the plugin's name, such as `sample_find-insecure`.

### Full access

Off by default. With **Full access** on, clients also get:

| Tool | What it does |
| --- | --- |
| `update_item` | Edits a saved request, folder or collection: name, URL, headers, body, auth, scripts and so on. It is refused while the item has unsaved edits in the app, so it can't overwrite your work. |
| `delete_item` | Deletes a request, folder or collection with everything in it. |
| `set_variable` | Sets a variable in an environment, a collection or the globals. |
| `import_collection` | Imports a Postman, Insomnia, OpenAPI or cURL source from its text. |
| `query_database` | Runs one read-only SQL statement on a [database connection](databases.md) of the workspace: at most 1,000 rows and 30 seconds. |

These are one switch because editing scripts already allows the rest: a script can set variables, send requests and query databases. Edits are ordinary changes in the workspace's git history, so with automatic commits on you can look at them and undo them there.

## Security

- The server listens on `localhost` only, so other computers can't reach it.
- Every call needs the token from the copied configuration. PostFree creates it the first time you turn the server on and keeps it in the app's settings file (see [Where settings are stored](preferences.md#where-settings-are-stored)). Anyone with the token can send requests with your variables, secrets included, to any address, so keep it private.
- Calls from web pages on other sites are refused, even with the token.
- Secret environment values are never listed. They are still used when a request is sent, and a response can contain whatever the API returns.

## Limits

- Tools only: the server offers no MCP resources or prompts, and sends no notifications.
- WebSocket, gRPC and other session requests can be listed and read, but not sent: their sessions run in the app.
- `run_collection` answers when the run ends, with no progress before that.
- [Request hooks](plugins.md#request-hooks) of plugins run for `send_request`, but not for `http_request` or `run_collection`.
- It works on the workspace open in the app. With no workspace open, every tool reports that.
