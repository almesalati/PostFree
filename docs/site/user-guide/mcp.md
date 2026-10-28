# MCP server

PostFree can run a [Model Context Protocol](https://modelcontextprotocol.io) server, so MCP clients on your computer (editors and other tools that speak MCP) can work with the workspace open in the app: list its requests and environments, read and create requests, and send them.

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

The server starts with the app whenever the setting is on. Clients that take a command line instead of a config file need the same URL and `Authorization` header.

## Tools

| Tool | What it does |
| --- | --- |
| `list_requests` | Collections, folders and requests, one per line: id, method (or kind), path and URL. An optional `query` keeps only matching lines. |
| `get_request` | A saved request as JSON: method, URL, params, headers, body, auth, scripts and settings. |
| `list_environments` | Environments and their variables with current values. Secret values are hidden. The active one is marked. |
| `send_request` | Sends an HTTP or GraphQL request with the active environment, or the one named in `environment`. Scripts run, and history, cookies and variable changes are kept as for **Send**. Returns the status, time, headers, test results, console output and body (the body is cut off after 100,000 characters; binary bodies are summarized). If the request's tab has unsaved edits, those are sent. |
| `create_request` | Creates an HTTP request in a collection or folder (`parentId` from `list_requests`) with a name, method, URL, optional headers and an optional body. A body that is valid JSON is sent as JSON. |

WebSocket and gRPC requests can be listed and read, but not sent: their sessions run in the app.

## Security

- The server listens on `localhost` only, so other computers can't reach it.
- Every call needs the token from the copied configuration. PostFree creates it the first time you turn the server on and keeps it in the app's settings file (see [Where settings are stored](preferences.md#where-settings-are-stored)). Anyone with the token can send the workspace's requests with your environments, so keep it private.
- Calls from web pages on other sites are refused, even with the token.
- Secret environment values are never listed. They are still used when a request is sent, and a response can contain whatever the API returns.

## Limits

- Tools only: the server offers no MCP resources or prompts, and sends no notifications.
- Existing requests, folders and environments can't be changed or deleted through it, and collections can't be run. Use the app for those.
- It works on the workspace open in the app. With no workspace open, every tool reports that.
