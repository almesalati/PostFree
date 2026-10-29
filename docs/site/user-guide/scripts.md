# Scripts

Scripts are JavaScript that runs before a request is sent (pre-request) and after its response arrives (post-response, also called tests). They use a Postman-compatible `pm` object: read and set variables, change the outgoing request, assert on the response, and steer a collection run. The full API is in the [pm API reference](pm-api.md).

Scripts run for HTTP and GraphQL requests, both when you send a single request and in the [collection runner](collection-runner.md) and [monitors](monitors.md). WebSocket and gRPC requests don't run scripts.

## Where scripts live

| Item | Where to edit |
| --- | --- |
| Request | The request tab's **Scripts** tab. A dot on the tab means the request has scripts. |
| Folder | The folder tab's **Scripts** tab. |
| Collection | The collection tab's **Scripts** tab (a collection is the top-level folder). |

Each item has two stages, **Pre-request** and **Post-response**. A stage holds an ordered list of steps; each step has an optional name, its code and an **Enabled** check box. Scripts are saved in the item's file with the rest of the request or folder, so they are shared through git. See [Workspace files](../workspace-format/files.md).

## Execution order

For one send:

1. Pre-request steps of the collection, then of each folder from the outermost to the innermost, then of the request.
2. The request is sent.
3. Post-response steps in the same order: collection, folders, request.

Within an item, steps run top to bottom and disabled steps are skipped. Inherited and own steps share the same request and the same variables.

The Scripts tab shows this pipeline on the left: inherited steps (with a lock icon and a link to the folder or collection that owns them), the item's own pre-request steps, a **Send** marker, then inherited and own post-response steps. Inherited steps are read-only here; click the owner link to open the folder or collection and edit them.

### Errors

- A failing pre-request step stops the run: later steps don't run and the request is not sent.
- A failing post-response step stops the remaining post-response steps.
- Tests, console lines and variable changes made before the error are kept.

The error shows above the response tabs and names the item, for example:

```text
Pre-request script of 'Get user': token is not defined
Post-response step 'Check schema' of 'Users': expected 'a' to equal 'b'
```

The short form is used when a stage is a single unnamed step. With several steps, the step name (or `Step n` for an unnamed step) appears in the error.

## Editing steps

| Action | Button | Key (in the step list) |
| --- | --- | --- |
| Add a step after the selected one | **+** next to the stage title | Insert |
| Delete the selected step | Delete step | Del |
| Rename | The name box above the editor | F2 |
| Enable or disable | The check box on the row or **Enabled** | Space |
| Move | Move up / Move down, or drag a row | Alt+Up / Alt+Down |

The step name is shown in console lines and errors. An unnamed step is labelled `Step 1`, `Step 2`, and so on by position.

> [!NOTE]
> A stage with a single enabled, unnamed step is saved as a plain script, the same shape as an imported Postman script. Anything else is saved as a step list.

## The script editor

The editor highlights JavaScript and offers completion for the scripting API.

Completion opens:

- after `.` (members of `pm`, `pm.response`, `console`, assertion chains and so on);
- after `("` or `('` as the first argument of variable and header methods, such as `pm.environment.get("`, listing the variable names of that scope or the last response's header names;
- after `{{` inside a string, listing variable names and dynamic variables;
- on Ctrl+Space, at once.

When opened by typing, completion waits for Preferences > General > **Autocomplete delay (ms)**. Tab or Enter accepts, Esc closes. Nothing is suggested inside comments or unrelated strings.

What completion knows:

- The `pm` surface, with each member's signature and a short description. Members that only make sense after the response (`pm.response`, `pm.test`, `pm.expect`) are offered in post-response scripts only.
- Variable names of each scope (environment, collection, globals, local, iteration data), labelled with the scope they resolve from.
- In post-response scripts, the header names and the JSON body paths of the tab's last response: typing `pm.response.json().` lists the top-level properties, and the chain continues into nested objects and the first element of arrays. A one-line alias such as `const body = pm.response.json();` works too.
- Snippets: **test status is 200**, **test body has property**, **save token to environment** (post-response only), **set header** and **sendRequest**.

Suggestions are ranked by prefix match first, then by fuzzy match; among equal matches, the ones you accepted recently in this session come first.

## Console output

`console.log`, `info`, `warn`, `error` and `debug` write to the response's **Console** tab and the Console panel (View > Panels > Console). When a stage has more than one step, each line is prefixed with the step name, for example `[Check schema] status ok`. See [Responses](responses.md#console).

## Variables set by scripts

Scripts read and write the same scopes as `{{variable}}` references (see [Variables](variables.md)):

| Scope | Lasts |
| --- | --- |
| `pm.environment` | Saved after the send as current values of the active environment (local to your machine; secret variables stay secret). With no active environment, or with **Send with environment**, changes are discarded after the send. |
| `pm.collectionVariables`, `pm.globals` | The send, or the whole collection run. They are not written back to the collection or the workspace. |
| `pm.variables` (`set`) | The send, or the whole collection run. |
| `pm.iterationData` | The current iteration of a collection run. |

Pre-request changes to `pm.request` (URL and query params, method, headers, body, auth) are what gets sent. They apply to a copy of the request; the saved request is never changed.

## Changing the response

Post-response scripts can rewrite the response with `pm.response.setBody`, `pm.response.setStatus` and the `pm.response.headers` methods, for example to unwrap an API envelope or drop a noisy header. Later post-response steps see the changed response and it becomes the send's response; the response as received is kept as well. See [Changing the response](pm-api.md#changing-the-response).

`pm.visualizer.set(template, data)` renders an HTML view of the response from a Handlebars-style template. See [pm.visualizer](pm-api.md#pmvisualizer).

## The request as sent

Each send records what actually went out: the method, the final headers (including auth, cookies from the jar, `User-Agent` and the body's content headers) and the body. Text bodies (raw, JSON, GraphQL, URL-encoded forms) are kept up to 64 KB; a multipart body is recorded as a short description such as `multipart/form-data, 3 parts` and a file body as `file name.ext`. Answers to secret `{{$prompt}}` variables are masked, also inside a Basic `Authorization` header.

## Sandbox and limits

Each step runs in its own fresh JavaScript engine. A variable or function declared in one step is not visible in the next; pass values between steps through `pm.variables` or another scope. Scripts have no access to .NET, the file system or modules (`require` is not defined); the only way out is `pm.sendRequest`. A script can't read files, but it can name a file to upload (a form-data file part or a file body). Only files in the workspace folder are allowed, and never its `.postfree` or `.git` folders. See [Files from scripts](pm-api.md#files-from-scripts).

Limits are set in Preferences > Scripting > Sandbox:

| Setting | Default | Range | Effect |
| --- | --- | --- | --- |
| Script timeout (ms) | 10000 | 100 to 600000 | A script running longer is stopped with "Script timed out after 10s." |
| Memory limit (MB) | 256 | 16 to 4096 | A script allocating more is stopped. |
| Recursion limit | 256 | 16 to 10000 | Deepest call stack a script may build. |
| Allow pm.sendRequest | On | | Off: `pm.sendRequest` throws "pm.sendRequest is disabled in Preferences → Scripting." |
| Allow files outside the workspace | Off | | On: scripts may upload files from anywhere on this computer. `.postfree`, `.git` and the app data folder stay off limits. |
| Strict mode | Off | | Runs scripts as `"use strict"` JavaScript (undeclared variables are errors). |

The timeout applies to each step separately, and time spent waiting for `pm.sendRequest` counts toward it. Cancelling the request also stops a running script.

Scripts run off the UI thread, so a slow script doesn't freeze the app.
