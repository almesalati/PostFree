# MCP server

PostFree can run a [Model Context Protocol](https://modelcontextprotocol.io) server, so MCP clients on your computer (editors and other tools that speak MCP) can work with the workspace open in the app: read its requests, environments and responses, create requests, collections and environments, send requests, run collections, compare and check responses, and, if you allow it, edit and organize the workspace, use its git history and work with its databases.

The server is part of the running app. It works on the open workspace through the app itself: a request it sends opens in a tab, as if you had pressed **Send**, and a request it creates appears in the sidebar and is committed like any other change.

## Turning it on

1. Open **Preferences > MCP server**.
2. Turn on **Allow MCP clients**. The hint under **Port** shows `Listening on http://localhost:47615/mcp/` (or why it could not start, such as a port in use).
3. Under **Add to a client**, pick your client and click **Copy**. The line above the text says where it goes: a command to run in a terminal, or an entry for the client's config file. The token is hidden in Preferences, but the copied text has it, so keep it private. For a client that isn't in the list, pick **Other (JSON)**:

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
5. **Ask before sending or deleting** is on: you are asked before a client sends, syncs or deletes anything. See [Ask before sending or deleting](#ask-before-sending-or-deleting).

![The MCP server card in Preferences](../images/user-guide/mcp-server.png)

The server starts with the app whenever the setting is on. A client you set up another way needs the same URL and `Authorization` header. After you change the port or make a new token (**New token…**, or a reset of the preferences), remove PostFree from the client and add it again.

## Tools

| Tool | What it does |
| --- | --- |
| `get_workspace` | The open workspace: collections, active environment, open tabs and their unsaved edits, the request you are looking at, and whether edits are allowed. With full access, also its database connections. |
| `list_requests` | Collections, folders and requests, one per line: id, method (or kind), path and URL. An optional `query` keeps only matching lines. |
| `get_request` | A saved request, folder or collection as JSON, with auth and scripts. |
| `list_environments` | Environments and their variables with current values. Secret values are hidden. The active one is marked. |
| `get_response` | An earlier response from the request's [history](response-history.md), without sending anything. |
| `generate_code` | A [code snippet](code-snippets.md) for a saved request, with `{{variables}}` left as they are. |
| `send_request` | Sends a saved HTTP or GraphQL request with the active environment, or the one named in `environment`. Scripts run, and history, cookies and variable changes are kept as for **Send**. Returns the status, time, headers, test results, console output and body, with a hint when it failed or a variable had no value. If the request's tab has unsaved edits, those are sent. |
| `http_request` | Sends a one-off request without saving it or opening a tab. `{{variables}}` resolve. |
| `run_collection` | Runs a collection or folder with its scripts, optionally several times or once per row of `data`, and returns each result with its failed tests. |
| `call_grpc` | Calls the method of a saved gRPC request, or another `service`, `method` and `message` on its server, and returns the status, trailers and messages. A stream is read for up to `seconds` (15, at most 45) or 100 messages. |
| `send_websocket` | Connects a saved WebSocket request, sends `messages`, listens for `seconds` (5, at most 45) or until `maxMessages` came, closes, and returns the messages in order. |
| `compare_responses` | What differs between two kept responses of a request: status, headers and body. With two `environments` it sends the saved request in both and compares the answers. |
| `check_response` | Checks a kept JSON response against a JSON Schema: the one given, or the one [saved with the request](responses.md). Without either it returns a schema made from the response. |
| `generate_tests` | A test script made from a kept response. It is only returned, not saved. |
| `export_collection` | A request, folder, collection or all of them as Postman, OpenAPI, Insomnia, HAR, `.http` or cURL text. Passwords and tokens written in them are left out. An export over 100,000 characters is refused, not cut. |
| `create_collection`, `create_folder` | Creates a collection or a folder, with its description, auth and (for a collection) variables. |
| `create_request` | Creates a request of any kind with its method, URL, query and path parameters, headers, body (text, JSON, form, GraphQL), auth and settings. `open: false` creates it without opening a tab. |
| `create_environment` | Creates an environment with variables and secrets, optionally in a folder or only for one collection. |
| `add_secret` | Adds a new secret to an environment. Without a value, PostFree asks you to type it, so the client never sees it. |
| `duplicate_item` | Copies a request, folder or collection. |
| `select_environment` | Makes an environment the active one, as the picker in the toolbar does, or none. |
| `open_item`, `close_tabs` | Shows you a request, folder, collection, environment, saved query or the home page, and closes tabs. Pinned tabs and unsaved edits stay open. |
| `list_workspaces` | The workspaces you opened lately. |
| `check_variables` | Variables that requests use but nothing defines, and variables nothing uses. |
| `mock_server` | Starts or stops the local [mock server](mocks.md), or tells its status. |
| `list_monitors`, `run_monitor` | Lists [monitors](monitors.md) with their last run, and runs one now. |
| `list_cookies` | The cookies PostFree keeps, without their values. |
| `git_status`, `git_history`, `git_diff` | The branch, uncommitted files, commits, and what changed, field by field. Secret-looking values are hidden. |

`send_request`, `http_request`, `get_response` and `compare_responses` take a `filter`, a [JSONPath](responses.md) into a JSON body, so a client can read the part it needs. Text is cut off after 100,000 characters, and binary bodies are summarized.

[Plugins](plugins.md) can add tools of their own. They are listed under the plugin's name, such as `sample_find-insecure`.

### Full access

Off by default. With **Full access** on, clients also get:

| Tool | What it does |
| --- | --- |
| `update_item` | Edits a saved request, folder or collection: name, URL, headers, body, auth, scripts and so on. It is refused while the item has unsaved edits in the app, so it can't overwrite your work. |
| `move_item` | Moves requests and folders, one or many, or changes their order. |
| `sort_items` | Orders a folder by name, method or URL, optionally with every folder below it. |
| `replace_text` | Finds and replaces text in URLs, headers, bodies, scripts, auth and descriptions of a folder or the whole workspace, with a preview. It changes nothing if one of the items has unsaved edits. |
| `rename_variable` | Renames a variable where it is defined and everywhere it is used. |
| `save_example` | Saves an earlier response as an example of its request. Known secrets and cookies are left out. |
| `update_environment` | Renames, moves, locks or activates an environment, and sets or removes its variables. |
| `delete_environment` | Deletes an environment. |
| `delete_item` | Deletes requests, folders or collections with everything in them. |
| `set_variable` | Sets a variable in an environment, a collection or the globals. |
| `import_collection` | Imports a Postman, Insomnia, OpenAPI or cURL source from its text. |
| `open_workspace` | Switches to another workspace you opened before. Unsaved edits stay as drafts in the one it leaves. |
| `save_tabs` | Saves the unsaved edits of open tabs. |
| `save_monitor`, `delete_monitor` | Creates, changes or deletes a monitor. |
| `clear_cookies` | Deletes all cookies, or those of a domain or with a name. |
| `git_commit`, `git_branch`, `git_sync` | Commits, creates, switches, merges, renames and deletes branches, and syncs with the server. A merge with conflicts is left for you to resolve in the app. |
| `git_restore`, `git_revert`, `git_discard` | Brings one item back to an earlier version, undoes a commit, or throws away uncommitted changes. |
| `describe_database` | The schemas, tables, views, columns and functions of a [database connection](databases.md), or one table in full: keys, constraints, indexes, size and its `CREATE` statement. |
| `query_database` | Runs one read-only SQL statement, or a saved query, and returns the rows as JSON or CSV: at most 1,000 rows and 30 seconds. It says when there are more rows. On PostgreSQL it can use another `database` of the server. |
| `explain_query` | The plan of a statement. On PostgreSQL, `analyze` runs it read-only and adds the measured times, the slowest steps and wrong row estimates. |
| `execute_sql` | Changes a database, [after you allow it](#changes-to-a-database). |
| `list_queries`, `get_query`, `save_query` | Lists, reads, creates and changes saved queries. A query with unsaved edits in the app isn't overwritten. |
| `sql_history` | The SQL run lately on this computer, with its time, rows and error. |

Full access also allows scripts and files (form files and binary bodies) in `create_request` and `http_request`.

These are one switch because editing scripts already allows the rest: a script can set variables, send requests and query databases. Edits are ordinary changes in the workspace's git history, so with automatic commits on you can look at them and undo them there.

## Ask before sending or deleting

On by default. You are asked before a client:

- sends a request, or runs a collection or monitor. You see the method, the URL with its variables filled in, the environment and the body.
- turns on or changes a monitor that is on, because it sends on its own from then on.
- deletes an item, environment, monitor, cookies or branch, or discards uncommitted changes.
- syncs with the server.

Creating, editing and organizing go ahead without a question: they are in the git history, where you can undo them.

**Where you are asked.** In a PostFree notification at the top of the screen, above your other windows, even when PostFree is in the background or minimized. On Windows it comes with a sound, and its taskbar button flashes. It doesn't take the keyboard focus, and its allow buttons work after a moment, so a click or key meant for another app allows nothing.

A client that supports MCP elicitation (questions from a server) asks you at the same time. Answer in either place: the first answer counts, the notification closes, and PostFree tells the client to close its question. Closing the notification without a choice leaves the question open in the client, and the notification is back when you return to PostFree. Closing the client's question without a choice leaves the notification open too; closing both counts as a no. With a client that can't ask, closing the notification counts as a no.

Some clients close the question by themselves because they have nowhere to show it, for example when they run without a terminal. A script that calls the server directly can't show it either. Then only the notification asks.

An unanswered question counts as a no, after 10 minutes while the client asks too, else after 45 seconds. A call is also refused if what it would send changes while you are asked.

### Changes to a database

`execute_sql` always asks, also when **Ask before sending or deleting** is off, because no git history can bring data back. You see the connection, the server and database it goes to, and the whole SQL, with a warning when it drops something or changes every row of a table. There is no "until PostFree closes" here: each call is a new question.

- The statements run in one transaction: all of them apply, or on the first error none. `BEGIN` and `COMMIT` in the SQL are refused, and statements that can't run in a transaction, such as `VACUUM`, fail.
- SQL over 8,000 characters, or with characters that can't be shown, is refused without a question.
- A connection set to read-only stays read-only.
- What ran, and what failed, is in the [query history](databases.md).

### Allowing a host

For a send you can choose **Allow once**, or **Allow** *host* **until PostFree closes**. The second covers later sends to the same host from any client. You are asked again when:

- a request goes to another host, or uses `http` where you allowed `https`.
- scripts or OAuth 2 settings are involved that you haven't allowed yet, or an address in a variable they can read has changed.
- PostFree can't tell the host before sending, for example because it is generated. WebSocket connections count as such.
- a gRPC call isn't encrypted where you allowed `https`, or skips the certificate check.

Turning the MCP server or one of its settings off or on forgets the hosts you allowed.

Turn the question off in **Preferences > MCP server** to let clients send and delete on their own. These are not covered by it:

- Tools of [plugins](plugins.md): a plugin that sends requests does so without this question.
- A monitor that is already on: with full access a client can edit the requests it runs.
- A client set up to answer questions for you. Then the answer isn't yours.

## Secrets

Clients can add secrets to an environment and use them as `{{name}}`, with these guards:

- The value is kept on this computer, never in the workspace's shared files. A new environment variable whose name looks like a secret's (`token`, `apiKey`, `password`) is made a secret.
- Clients can't read it back. Secret values are masked in every tool's result, also when a server echoes one or a script logs it.
- A password or token is refused as a literal value in a saved request's auth or `Authorization` header, and so is a variable with a secret's name in a collection or the globals.
- Replacing or removing a secret, or deleting an environment that has one, asks you first, whatever the other settings are.
- A secret left for you to type is always typed in PostFree, never in the client.

Masking finds the value itself and its URL, JSON and HTML forms, not other encodings such as Base64, and not values shorter than 4 characters. A client you let send requests can send a secret to any address, so check the URL when you are asked.

## Security

- The server listens on `localhost` only, so other computers can't reach it.
- Every call needs the token from the copied configuration. PostFree creates it the first time you turn the server on and keeps it in the app's settings file (see [Where settings are stored](preferences.md#where-settings-are-stored)). Anyone with the token can send requests with your variables, secrets included, to any address, so keep it private.
- Calls from web pages on other sites are refused, even with the token.
- Secret environment values are never shown to clients. They are still used when a request is sent. See [Secrets](#secrets).

## Limits

- Tools only: the server offers no MCP resources or prompts, and sends no notifications. Questions to you are the only thing it asks of a client.
- gRPC and WebSocket sessions last for one call: nothing stays open for the next one. Server-Sent Events, Socket.IO and MQTT requests can be listed and read, but not sent.
- `run_collection` answers when the run ends, with no progress before that.
- [Request hooks](plugins.md#request-hooks) of plugins run for `send_request`, but not for `http_request` or `run_collection`.
- It works on the workspace open in the app. With no workspace open, every tool reports that.
