# Response history

Every time you send an HTTP or GraphQL request, PostFree records the response in that request's response history. You can go back to an earlier response, view it in the normal response viewer, and compare the bodies of two responses side by side.

Response history is local: it lives on your machine in the workspace's `.postfree/` folder, which is never committed or synced. For the git history of the request file itself (who changed the request and when), use **History…** on the request instead; see [Git](git.md).

## What is recorded

One entry per send, failures included:

| Field | Notes |
| --- | --- |
| Time | When the response was received. |
| Method and URL | The URL as sent, with variables resolved. Answers to secret `{{$prompt}}` variables are masked. |
| Status and reason | A send that produced no response is recorded with status `Error` and the error message as the reason. |
| Duration | Total time, plus time to first byte when it was measured. |
| Size | The full body size. |
| Headers and content type | All response headers. |
| Request | The headers and body as sent, with credentials masked: headers with names such as `Authorization` or `Cookie`, and the values of secret variables. Also the request as it was in the editor, with its `{{variables}}`, unless its body is over 1 MB. |
| Body | Up to the first 1 MB. Text bodies are stored as text, binary bodies as Base64. A cut body shows `(body kept: 1 MB)` after its size. |

Test results and console output are not recorded.

## Where it is stored

```text
<workspace>/.postfree/responses/<request id>/<timestamp>.json
```

Each response is its own small file, so recording a response is a single write. Older entries are deleted when a new one is added.

## Retention

| Setting | Where | Default |
| --- | --- | --- |
| Response history limit | Preferences > Requests | 25 responses per request (1 to 1000) |

The limit applies per request and is enforced on the next send of that request.

To delete history:

- One request: **Clear history** in the History tab (asks for confirmation), or select entries and press **Delete**.
- The whole workspace: Preferences > Data > Open workspace > Response history > **Clear…**.

## Opening the history

| From | How |
| --- | --- |
| Response pane | The **History** tab, the `Latest` dropdown in the header bar, or More actions > **Response history**. |
| Keyboard | Ctrl+Shift+H while focus is in the response pane. |
| Empty response pane | The **Response history** button. If the tab has no response yet, the newest recorded one is loaded into the tab and the History tab opens. |
| Sidebar | **Response history…** on a request's context menu opens the request; its history is in the response pane. |

### The Latest dropdown

The dropdown in the header bar lists `Latest` and every recorded response as `time   status   duration`, newest first. Picking one shows it in the viewer; picking `Latest` goes back. **Response history…** at the bottom opens the History tab.

## The History tab

Each row shows when the response was received (the time for today, date and time otherwise), a `latest` marker on the newest one, the status, duration, size, method and URL. The tooltip on a failed entry shows the error.

| Action | How |
| --- | --- |
| View | Click one entry. |
| Restore the request | Select one entry, then **Restore request**. |
| Compare | Ctrl+click two entries, then **Compare**. |
| Delete | Select one or more entries, then **Delete** (or the Delete key). |
| Clear | **Clear history** deletes every recorded response of this request. |

## Viewing a past response

A viewed entry replaces the body, headers, cookies, status, time and size in the response pane. A banner reads "Viewing history from 14:32 (read-only)" (with the date when it's not from today) and has a **Back to latest** button. The JSONPath filter, if open, re-runs against the entry being viewed. Copy, save and open-in-editor actions act on the entry being viewed.

The **Request** tab shows the request that got this response. **Restore request**, in the banner, puts that request back in the editor: method, URL, params, headers, body, auth, scripts and settings. It comes back as unsaved edits, so nothing in the workspace changes until you save. PostFree asks first if the tab already has unsaved edits. The description, examples and response schemas stay as they are now.

Responses recorded by version 0.9.0 or earlier have only the method and URL, so their request can't be restored.

## Comparing two responses

Select two entries in the History tab and choose **Compare**. The view shows:

- A title with both times and status codes; the older response is always on the left.
- A summary: `3 changed, 1 added, 0 removed`, or "Bodies are identical."
- The two bodies side by side, line by line, with line numbers. Removed and changed lines are marked on the left, added and changed lines on the right. Both sides scroll together.

JSON bodies are pretty-printed before they are compared, so formatting differences don't show up as changes. A binary body is compared as the placeholder `(binary body, <size>)`. Only bodies are compared, not headers.

**Back** (or Esc) returns to the list.
