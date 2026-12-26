# MCP server

PostFree can run a [Model Context Protocol](https://modelcontextprotocol.io) server, so MCP clients on your computer (editors and other tools that speak MCP) can work with the workspace open in the app: read its requests, environments and responses, create requests, collections and environments, send requests, run collections, and, if you allow it, edit the workspace.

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
5. **Ask before sending** is on: PostFree asks you before a client sends anything. See [Ask before sending](#ask-before-sending).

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
| `create_collection`, `create_folder` | Creates a collection or a folder, with its description, auth and (for a collection) variables. |
| `create_request` | Creates a request of any kind with its method, URL, query and path parameters, headers, body (text, JSON, form, GraphQL), auth and settings. `open: false` creates it without opening a tab. |
| `create_environment` | Creates an environment with variables and secrets, optionally in a folder or only for one collection. |
| `add_secret` | Adds a new secret to an environment. Without a value, PostFree asks you to type it, so the client never sees it. |
| `duplicate_item` | Copies a request, folder or collection. |

`send_request`, `http_request` and `get_response` take a `filter`, a [JSONPath](responses.md) into a JSON body, so a client can read the part it needs. Text is cut off after 100,000 characters, and binary bodies are summarized.

[Plugins](plugins.md) can add tools of their own. They are listed under the plugin's name, such as `sample_find-insecure`.

### Full access

Off by default. With **Full access** on, clients also get:

| Tool | What it does |
| --- | --- |
| `update_item` | Edits a saved request, folder or collection: name, URL, headers, body, auth, scripts and so on. It is refused while the item has unsaved edits in the app, so it can't overwrite your work. |
| `move_item` | Moves a request or folder, or changes the order of items. |
| `update_environment` | Renames, moves, locks or activates an environment, and sets or removes its variables. |
| `delete_environment` | Deletes an environment. |
| `delete_item` | Deletes a request, folder or collection with everything in it. |
| `set_variable` | Sets a variable in an environment, a collection or the globals. |
| `import_collection` | Imports a Postman, Insomnia, OpenAPI or cURL source from its text. |
| `query_database` | Runs one read-only SQL statement on a [database connection](databases.md) of the workspace: at most 1,000 rows and 30 seconds. |

Full access also allows scripts and files (form files and binary bodies) in `create_request` and `http_request`.

These are one switch because editing scripts already allows the rest: a script can set variables, send requests and query databases. Edits are ordinary changes in the workspace's git history, so with automatic commits on you can look at them and undo them there.

## Ask before sending

On by default. When a client calls `send_request`, `http_request` or `run_collection`, PostFree shows the method, the URL with its variables filled in, the environment and the body, and waits for you. Nothing is sent unless you choose **Send** or **Run**. A call you don't answer within 45 seconds is refused, and so is one whose request or variables change while you are asked.

Turn it off in **Preferences > General > MCP server** to let clients send on their own. Tools of [plugins](plugins.md) are not covered: a plugin that sends requests does so without this question.

## Secrets

Clients can add secrets to an environment and use them as `{{name}}`, with these guards:

- The value is kept on this computer, never in the workspace's shared files. A new environment variable whose name looks like a secret's (`token`, `apiKey`, `password`) is made a secret.
- Clients can't read it back. Secret values are masked in every tool's result, also when a server echoes one or a script logs it.
- A password or token is refused as a literal value in a saved request's auth or `Authorization` header, and so is a variable with a secret's name in a collection or the globals.
- Replacing or removing a secret, or deleting an environment that has one, asks you first, whatever the other settings are.

Masking finds the value itself and its URL, JSON and HTML forms, not other encodings such as Base64, and not values shorter than 4 characters. A client you let send requests can send a secret to any address, so check the URL when PostFree asks.

## Security

- The server listens on `localhost` only, so other computers can't reach it.
- Every call needs the token from the copied configuration. PostFree creates it the first time you turn the server on and keeps it in the app's settings file (see [Where settings are stored](preferences.md#where-settings-are-stored)). Anyone with the token can send requests with your variables, secrets included, to any address, so keep it private.
- Calls from web pages on other sites are refused, even with the token.
- Secret environment values are never shown to clients. They are still used when a request is sent. See [Secrets](#secrets).

## Limits

- Tools only: the server offers no MCP resources or prompts, and sends no notifications.
- WebSocket, gRPC and other session requests can be listed and read, but not sent: their sessions run in the app.
- `run_collection` answers when the run ends, with no progress before that.
- [Request hooks](plugins.md#request-hooks) of plugins run for `send_request`, but not for `http_request` or `run_collection`.
- It works on the workspace open in the app. With no workspace open, every tool reports that.
