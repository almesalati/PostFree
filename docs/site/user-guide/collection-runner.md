# Collection runner

The collection runner sends every HTTP and GraphQL request of a collection or folder in order, runs their scripts, and lists the status, time and test results of each. It can repeat the run for several iterations and feed each iteration a row from a CSV or JSON data file.

## Opening the runner

| From | Runs |
| --- | --- |
| Collection context menu > **Run collection…** | That collection. |
| Folder context menu > **Run folder…** | That folder and its subfolders. |
| Toolbar **Run**, or Request > **Run collection…** | The collection of the sidebar selection; without one, the collection the sidebar shows, the active tab's collection, or the first collection. |

The runner window is modeless: you can keep working while it runs. Closing the window cancels a run in progress; Esc doesn't close it, and Enter starts a run.

![The collection runner after a run: its options, and every request with status, time and test results](../images/user-guide/collection-runner.png)

## Options

| Option | Description |
| --- | --- |
| Iterations (0 = one per data row) | How many times to run the requests. Starts at 1. Choosing a data file sets it to the number of rows. `0` means one iteration per data row, or one without a data file. |
| Delay between requests (ms) | Pause before each request except the first of the run. |
| Data file (CSV / JSON) | **Choose…** a `.csv` or `.json` file; the file name and row count are shown. The **×** button removes it. |
| Environment | The environment of the run: the workspace's active one until you pick another. Picking one here leaves the active environment as it is. |
| Stop on error | Ends the whole run at the first request that has an error. |

The footer shows how many HTTP and GraphQL requests run per iteration.

## Run order

Requests run depth first: a folder's own requests first, in their saved order, then each subfolder in turn. WebSocket and gRPC requests are skipped.

Each request goes through the normal pipeline: collection, folder and request pre-request scripts, the send, then the post-response scripts. See [Scripts](scripts.md). A request with `{{$prompt}}` variables asks for its values each time it runs.

## Data files

A data file supplies one row of values per iteration. In iteration *n* the runner uses row *n*; when there are more iterations than rows, the last row is repeated. Row values are available as:

- `{{column}}` in the URL, headers, body and auth. The data scope is narrower than environment, collection and global variables, so a data column overrides a variable with the same name (only local variables set with `pf.variables.set` win over it).
- `pf.iterationData.get("column")` in scripts.

The format is picked by extension: `.json` is read as JSON, anything else as CSV.

**CSV**: the first row is the header. Fields are separated by commas; quoted fields may contain commas, line breaks and `""` for a quote. Missing trailing fields are empty strings. A leading byte order mark is ignored.

```text
id,name,note
1,Ada,"first, and best"
2,Grace,"says ""hi"""
```

**JSON**: an array of objects. String values are used as they are; numbers, booleans, objects and arrays become their JSON text.

```json
[
  { "id": 1, "name": "Ada" },
  { "id": 2, "name": "Grace", "tags": ["x"] }
]
```

A file that can't be read or parsed shows "Could not read the data file: …".

## Flow control

A script can change what runs next with `pf.execution.setNextRequest(name)` (or the legacy `postman.setNextRequest(name)`):

- A request name jumps to the first request with exactly that name (case-sensitive) anywhere in the run order, so you can go back and loop.
- `null`, or a name that doesn't exist, ends the current iteration; the next iteration starts from the first request.
- Without a call, the next request in order runs.

```javascript
// Post-response script of "List page": keep paging until there is no next link.
const next = pf.response.json().next;
if (next) {
    pf.collectionVariables.set("pageUrl", next);
    pf.execution.setNextRequest("List page");
} else {
    pf.execution.setNextRequest(null);
}
```

> [!NOTE]
> A loop without an exit runs until you cancel it.

## Variables during a run

One set of variables spans the whole run, so a value set by one request's script is visible to every later request and iteration. This applies to `pf.environment`, `pf.collectionVariables`, `pf.globals` and `pf.variables`. Iteration data is replaced at the start of each iteration.

When the run ends (finished or cancelled), changes to environment variables are saved as current values of the active environment, as after a single send. Collection variables and globals set by scripts are not written back. Cookies received during the run are saved to the cookie jar.

## Results

Each executed request adds a row:

| Column | Content |
| --- | --- |
| # | Iteration number (from 1). |
| Method | The request method. |
| Request | The request name. |
| Status | Status code and reason, or `Error` when no response arrived. |
| Time | Response time in ms. |
| Passed / Failed | Number of passed and failed tests. |
| Problem | The script or send error, else the tests that failed and why (full text in the tooltip). |

Double-click a row, or select it and press `Enter`, to open its request in the main window.

The footer summary updates while the run is going and ends with the total time, for example:

```text
Finished in 1834 ms · 24 requests · 40 passed · 2 failed · 1 error
```

A cancelled run says `Cancelled after …` instead.

**Stop on error** reacts to errors only (a failed send, a script error, a request that needs input it didn't get). Failed tests don't stop the run.

**Cancel** stops the run, including a request in flight; the rows already listed stay. Running again clears the list.

The runner has no export of its results. To run a collection on a schedule and keep a history of runs, use [monitors](monitors.md).
