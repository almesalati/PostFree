# Performance

Performance is a feature requirement in PostFree, not a later pass. Every change is expected to keep startup, typing, tab switching, sending and rendering at least as fast as before, and to show that with measurements.

## Rules

- **Measure hot paths before and after a change**, with `--perf` and the benchmarks below.
- **Prefer allocation-free and incremental work**: virtualize lists, debounce, cache, and compute only what is visible.
- **Never block the UI thread.** File I/O, git, parsing large JSON, imports and network work run off the UI thread; only their results are applied on it, with `Dispatcher.InvokeAsync` (through `Ui.InvokeAsync`), never `Invoke`.
- **No single UI-thread step over about 50 ms.** Longer UI work is split into slices that yield to input and rendering.
- **No `.Result` or `.Wait()` on the UI path.** Core uses `ConfigureAwait(false)` on every `await`; the build enforces it (CA2007 is an error in `src/PostFree.Core`).

Examples of these rules in the code: workspace request files are parsed in parallel; saves skip files whose bytes didn't change; imports batch their file writes and build tree nodes on the thread pool; session writes are debounced, and session and settings are written on the pool; the collection runner adds result rows once per frame into a virtualizing list; response history lists read metadata only, never bodies.

## The --perf flag

```shell
dotnet run --project src/PostFree.Avalonia -c Release -- --perf
```

With `--perf`, the app (`src/PostFree.Avalonia/Perf.cs`) appends timings to `perf.log` in the app data folder (`%APPDATA%\PostFree.Avalonia\perf.log` on Windows; see [Local state](../workspace-format/local-state.md#application-data)). Set `POSTFREE_PERF_LOG` to write to another file, for example to keep concurrent runs apart. `--perf-auto` enables the same logging and skips the session restore (no automated scenario runs in this build).

Each run starts with a header line, then one line per measurement: a name and the time in milliseconds. For example (the numbers depend on the machine and workspace):

```text
--- 2026-10-27 14:03:11 run
process start → window shown                     612.4 ms
workspace files read                              88.1 ms
workspace view-models built                       21.7 ms
window shown → workspace interactive             240.3 ms
process start → workspace interactive            853.0 ms
tab open → rendered                               35.2 ms
```

What is measured:

| Kind | Examples |
| --- | --- |
| Startup | `process start → window shown`, `window shown → workspace interactive`, `process start → workspace interactive`, `shell built after first frame`, `dock layout restored` |
| Work on a thread | `workspace files read`, `branch switch: checkout (pool)`, `session saved` |
| UI-thread steps | `tree sync (view-models)`, `sidebar rows (UI thread)`, `import adopt (UI thread)`, `reload: reconcile (UI thread)`, `palette apply`, `variable highlight` |
| Until rendered | `tab open → rendered`, `tab switch → rendered`, `response received → rendered`, `json filter → rendered`, `search filter → rendered` |

"Rendered" timings end once the UI has laid out and drawn the result: the next frame, then idle priority. `tab switch → next frame` ends at the frame that shows the change, without waiting for background work.

Unhandled exceptions are logged as `--- crash:` lines.

## UI stall watchdog

A background thread posts a no-op to the UI dispatcher every 100 ms at input priority and measures how long it waits. Any wait over 200 ms is logged as a stall, with the last user action:

```text
2026-10-27 14:05:42.118 UI stall     340 ms, last command: click SendButton (0.3s ago)
```

The last command is recorded for button and menu clicks, double-clicks, key presses with modifiers (and Enter, Delete and F1 to F12), and named commands that view-models record with `Perf.Command` (for example `sync`). Give icon-only buttons an `x:Name` or a string tooltip so their stalls can be attributed.

The watchdog always runs in debug builds and runs in release builds with `--perf`.

> [!NOTE]
> The watchdog threshold (200 ms) is a safety net for the log. The target for any single UI-thread step is about 50 ms; the benchmarks and `CollaborationTests` measure against that.

## Benchmarks

Benchmarks are xUnit tests marked `[Fact(Explicit = true)]`, skipped in normal runs. Run them in Release with `-- --explicit only`:

```shell
dotnet test --project tests/PostFree.Core.Tests -c Release -- --explicit only
dotnet test --project tests/PostFree.Avalonia.Tests -c Release -- --explicit only --filter-class "*UiPerfTests"
dotnet test --project tests/PostFree.Avalonia.Tests -c Release -- --explicit only --filter-class "*WorkloadPerfTests"
```

Results are written to the test output and the console. Run a benchmark several times, and compare runs on the same machine before and after your change.

### Core: PerfTests

`tests/PostFree.Core.Tests/PerfTests.cs`. Each line reads `PERF <name>: <ms> ms`, or `<ms> ms total, <us> us/op` for repeated operations.

| Test | Measures |
| --- | --- |
| `Workspace_load_save_rename_and_git` | A 5,100-request workspace: cold and warm load, saving one request (changed and unchanged), renaming a folder with 100 children, git init, commit after a one-file change, commit with nothing changed, file history. |
| `Git_init_commit_and_clone_2000` | 2,000 requests in 100 folders: initial commit, a later commit, first push, clone. |
| `Git_branch_switch_2000` | Switching between branches that differ in 340 of 2,000 requests. |
| `Collection_run_with_scripts` | Running 200 requests with scripts against a local server, first and warm. |
| `Prompt_scan_100k_without_prompts` | Scanning for `{{$prompt}}` 100,000 times; also asserts zero allocations. |
| `Variable_resolve_100k` | `{{variable}}` resolution 100,000 times: no variables, two variables, an unknown variable. |
| `Mock_match_100k_against_2000_examples` | Mock matching against 2,000 saved examples. |
| `Git_diff_of_a_2000_file_change_set` | Diffs and merge preview over 2,000 changed files. |
| `Text_diff_of_a_1MB_file` | Line diffs of a 1 MB file (scattered edits, identical, completely different) and word diffs. |

### App: UiPerfTests and friends

`tests/PostFree.Avalonia.Tests/UiPerfTests.cs`. These run the real app on the headless platform with Skia rendering, on a generated workspace of 2,000 requests in 100 folders over 4 collections, with an environment and `{{variables}}` everywhere.

Each line reads `UIPERF <name> <ms> ms   worst stall <ms> ms`: the wall time from the action to the rendered frames that follow, and the worst UI-thread stall seen on the way (the input latency). Typing scenarios report the average and maximum per keystroke.

| Test | Measures |
| --- | --- |
| `Ui_paths_on_2000_requests` | Window shown, opening the workspace, expand and collapse all, sidebar filter typing, opening and switching tabs (including tabs whose view was evicted), branch switch, command palette, typing in the URL box, key-value grid and body editor, rendering 1 MB and 10 MB JSON responses in pretty, raw and tree views, a send round trip, memory with 20 tabs open, and a leak check of closed tabs and windows. |
| `Sidebar_and_evicted_tab_paths` | Repeated runs of expand all / collapse all, the sidebar following tab switches into another collection, and showing an evicted tab, reported as p50, p90 and max of the worst UI step per run. |
| `Generate_perf_workspace` | Not a measurement: writes the 2,000-request workspace into the folder named by `POSTFREE_PERF_WORKSPACE`, for `--perf` startup runs of the real app. It fails when that variable is not set. |
| `ControlCostTests.Control_first_layout_costs` | First-layout cost of the controls a request tab is made of. |
| `DiffPerfTests.Diff_view_paths` | A diff view of a 25,000-line file, the inline / side-by-side toggle, and a 500-file change list. |

> [!TIP]
> `--filter-class "*UiPerfTests"` also selects `Generate_perf_workspace`. Set `POSTFREE_PERF_WORKSPACE` to a scratch folder, or use `--filter-method` to pick the measurements you want.

### App: WorkloadPerfTests

`tests/PostFree.Avalonia.Tests/WorkloadPerfTests.cs`, test `Palette_import_runner_history_on_2000_requests`: heavy workloads on the same 2,000-request workspace. It turns on `--perf` logging into a temporary `perf.log` (set `PF_NOPERF` to turn that off), so the app's own step timings are captured too.

Each line starts with `WORKLOAD` and reports the time, the **longest UI step** (the worst wait of a probe posted to the UI thread every 2 ms at input priority) and the **slowest frame** (layout and render):

| Section | Measures |
| --- | --- |
| `palette` | Typing in the command palette, with a calibration line for typing in a plain text box of the same window size. |
| `import` | Importing a generated 10 MB Postman collection and a 5 MB OpenAPI YAML document, with GC pause time and gen 2 collections. |
| `runner` | The collection runner over 500 requests against a local server, first and second run (requests per second). |
| `history` | Opening a response history of 25 entries of 1 MB each, and viewing one entry. |

Set `POSTFREE_WORKLOAD_ONLY` to one section name to run only that section. At the end, the matching lines of the temporary `perf.log` (palette, tree, sidebar, import and stall lines) are reported with a `PERFLOG` prefix, giving the step timeline behind each number. Set `POSTFREE_WORKLOAD_LOG` to also append all reported lines to a file.
