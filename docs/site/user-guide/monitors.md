# Monitors

A monitor runs a collection, or one folder of it, on a schedule and keeps the results. It is a scheduled [collection run](collection-runner.md): the same requests, scripts and tests, one iteration, no data file.

Monitors run in two places:

- **On this machine**, while PostFree is open with the workspace.
- **On the collaboration server**, for workspaces linked to a server. See [Mocks and monitors](../server/mocks-and-monitors.md) for the server side.

## Opening the Monitors window

| From | Opens |
| --- | --- |
| Workspace > **Monitors…** or the toolbar **Monitors** button | The window, with the first monitor selected. |
| A collection's context menu > **Monitor…** | That collection's monitor, or a new monitor for it if it has none. |
| The sidebar's **MONITORS** section (open button, or click a monitor) | The window, focused on that monitor's collection. |

There is one Monitors window per workspace. It is modeless, so you can keep working while it is open.

## Creating and editing a monitor

Choose **New monitor**, fill in the editor and choose **Save**.

| Field | Description |
| --- | --- |
| Name | Required. |
| Collection | The collection to run. Required. |
| Folder | `(whole collection)` or one of the collection's folders. |
| Environment | `No environment` or one of the workspace's environments. |
| Interval (minutes, at least 1) | Time between runs. |
| Enabled | Disabled monitors are never run on schedule; **Run now** still works. |
| Run on server only (don't run on this machine) | Shown only for a workspace linked to a server. This machine then skips scheduled runs of this monitor. |

The monitor definition is saved as `monitors/<name>.monitor.json` in the workspace and committed like any other change, so it reaches everyone who syncs the workspace, and the server. See [Workspace files](../workspace-format/files.md).

**Run on server only** is a preference of this machine, not part of the monitor file. It is stored in `.postfree/monitor-prefs.json`.

**Delete** removes the monitor after a confirmation. Its run history on the server stays on the server.

## Running on this machine

While a workspace is open, PostFree checks its monitors every 30 seconds. A monitor is due when it is enabled, isn't set to **Run on server only** (in a linked workspace), and has never run here or its last local run started at least one interval ago. A monitor that has never run on this machine therefore runs shortly after the workspace opens.

A local run:

- uses the workspace files as saved on disk, not unsaved edits in open tabs;
- uses your local current values of the chosen environment, secrets included;
- runs due monitors side by side, up to four at a time, so a slow one doesn't delay the rest;
- runs the request hooks of plugins that ask for it (see [Request hooks](plugins.md#request-hooks)); one that fails is an error of the run;
- stops after 10 minutes and records the timeout as an error;
- can't answer `{{$prompt}}` variables: a request that needs one fails with "This request needs user input".

**Run now** runs the selected monitor here immediately, enabled or not. If it is already running, the status line says so.

## Running on the server

**Run on server** syncs the workspace first (so the server sees your latest edits), then asks the server to run the monitor once and adds the result to the history. It needs a workspace linked to a server and a signed-in account. Secrets are not available on the server, since they never leave your machine. Requests with a file body or file form parts fail there (the paths name files on your machine, and the server never reads its own files for them); scripts can't upload files on the server either.

The server also runs enabled monitors on its own schedule. See [Mocks and monitors](../server/mocks-and-monitors.md).

## Run history

The lower part of the window lists the runs of the selected monitor, newest first. Each card shows the start time, where it ran (`Local` or `Server`), the duration and a summary:

```text
18/20 tests passed · 2 failed · 0 error(s)
```

Expand a card for a row per request: Request, Status, ms, Failed tests (the names of the tests that failed) and Error. Failed runs are highlighted. A run counts as failed when any test failed or any request had an error.

| History | Kept |
| --- | --- |
| Local runs | The last 50 runs per monitor, in `.postfree/monitor-runs.json` (local only, not committed). |
| Server runs | The last 20 server runs are fetched when you select a monitor, if you are signed in and the workspace is linked. |

The refresh button reloads the history. The monitor list shows each monitor's target, environment, interval and the result of its most recent run, local or server (`Passed …`, `Failed …` or `Never run`).

## Notifications

When a local run fails:

- A notification `Monitor "<name>" failed` with the number of failed tests and errors appears at the bottom right of the main window.
- The Monitors window, if open, shows a **Monitor failed** bar with the time and counts.
- The toolbar **Monitors** button shows a badge with the number of monitors whose last local run failed.

The sidebar's **MONITORS** section lists every monitor with a status dot for its last local run: passed, failed, never run, or a hollow dot for a disabled monitor. The tooltip shows the interval and the last result.

Failures of server-side runs show only in the Monitors window history.
