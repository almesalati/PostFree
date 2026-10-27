# Response viewer

When you send an HTTP or GraphQL request, the response appears in the response pane of the request tab. Before the first send, the pane says "Send a request to see the response (Ctrl+Enter)." and offers a **Response history** button that loads the newest recorded response of the request (see [Response history](response-history.md)).

While a request is in flight the pane shows a progress ring with a **Cancel** button.

## Header bar

| Item | What it shows |
| --- | --- |
| Status pill | Status code and reason phrase, for example `200 OK`. A failed send with no response shows `Error`. The colour follows the class: 2xx success, 3xx attention, 4xx caution, everything else critical. |
| Time | Total time in milliseconds. The tooltip splits it into time to first byte, download and total when the first-byte time was measured. |
| Size | Body plus headers. The tooltip lists the body and header sizes separately. |
| History dropdown | `Latest` or the time of the past response being viewed. Opens the list of recorded responses (see [Response history](response-history.md)). |

If the send failed, the error message appears in red above the tabs.

Buttons on the right:

| Button | Action |
| --- | --- |
| JSONPath filter | Opens the [filter bar](#jsonpath-filter). Shown only for JSON bodies. |
| Copy body | Copies the body text to the clipboard. |
| Save to file… | Saves the body bytes to a file. The suggested name is `response` plus an extension guessed from the content type (`.json`, `.html`, `.xml`, `.png`, `.jpg`, `.gif`, `.svg`, `.webp`, `.pdf`, `.txt`, otherwise `.bin`). |
| Clear response | Removes the response from the tab. |
| More actions | **Copy as JSON path**, **Open in external editor**, **Save as example**, **Response history**. |

- **Copy as JSON path** copies the JSONPath of the selected row in the Tree view, or of the value under the caret in the Pretty view (for example `$.items[2].name`).
- **Open in external editor** writes the body to a file in a `PostFree` folder under the system temp directory (`response-<date>-<time>` plus the extension) and opens it with the default application. JSON bodies are written pretty-printed.
- **Save as example** adds the response (status, headers, body) to the request's **Examples** tab. Saved examples are what [mock servers](mocks.md) return.

The request's send menu also has **Send and download**, which sends the request and then asks where to save the response body.

## Sections

The response has six tabs. Counts appear in the tab headers when there is something to count.

| Tab | Content |
| --- | --- |
| Body | The body, in four views (below). |
| Headers | Response headers (`Headers 12`). |
| Cookies | Cookies set by this response (`Cookies 2`). |
| Tests | Test results (`Tests 3/4` = 3 of 4 passed). |
| Console | Output of `console.*` calls in the request's scripts. |
| History | Recorded past responses of this request. See [Response history](response-history.md). |

## Body views

The Body tab has four views. The view you pick is remembered, so the next response opens in the same one.

| View | Default shortcut | Content |
| --- | --- | --- |
| Pretty | Ctrl+Alt+1 | JSON is pretty-printed and highlighted. HTML and XML (by content type) are highlighted. Anything else is shown as received. |
| Raw | Ctrl+Alt+2 | The body as received. |
| Tree | Ctrl+Alt+3 | A JSON tree (see [JSON tree](#json-tree)). Shows "Not JSON: …" when the body doesn't parse. |
| Preview | Ctrl+Alt+4 | Image responses (`image/*`, except SVG) are decoded and shown with their pixel size. HTML is not rendered: the view says "HTML preview isn't available. The markup is in Pretty." Other content types show "No preview for this content type." |

All body views are read-only editors.

### Folding

The Pretty view and the filter result can fold blocks. For JSON, every `{ }` or `[ ]` block that spans more than one line gets a fold marker. XML and HTML bodies fold by element. In very large JSON documents only the 20,000 outermost blocks are foldable.

### Long lines and large bodies

- Lines longer than 1,024 characters are broken for display, so a minified multi-megabyte body on one line stays responsive. Only the display is affected: copying, saving, scripts and **Save as example** use the original body.
- Bodies over 2 MB are shown raw and unhighlighted, with the note "Large response (size): shown raw." and a **Format anyway** button that pretty-prints and highlights them in the background. The Tree view and the JSONPath filter work on large bodies without this step.

### Find

Ctrl+F opens the editor's find panel in the body view on screen: Pretty, Raw, or the filter result while a filter is applied. From any other tab or view it switches to Pretty first.

## JSONPath filter

The filter bar narrows a JSON body to the parts you query. Open it with the filter button in the header bar or with Ctrl+Shift+F while focus is in the response pane. It is available only when the body is JSON.

Queries use JSONPath as defined in RFC 9535. Some examples:

| Query | Result |
| --- | --- |
| `$.items[0].name` | The `name` of the first item. |
| `$.items[*].id` | Every item's `id`. |
| `$..name` | Every `name` property at any depth. |
| `$.items[?@.price < 10].name` | Names of items whose price is below 10. |

Rules:

- The leading `$` is optional: `items[0].name`, `.items` and `[0]` are all accepted and prefixed with `$`.
- A query with exactly one match shows that value. Zero or several matches show a JSON array of the matches.
- The result is pretty-printed, highlighted and foldable. Ctrl+F searches it.
- The query runs 250 ms after you stop typing, in the background, so typing stays smooth on large bodies.
- An invalid query shows "Invalid JSONPath: …"; a body that isn't valid JSON shows "Body is not valid JSON: …".

Filter bar controls:

| Control | Action |
| --- | --- |
| Recent queries | The last 10 queries of this request, newest first. A query is kept when you press Enter, when focus leaves the box, or when you use **Copy result**. They are stored per request in `.postfree/json-filters/` (local only). |
| Copy result | Copies the filter result. |
| Close filter | Closes the bar (Esc in the box does the same). |

The Tree view's **Filter by this path** puts the selected node's path in the filter bar and switches to Pretty.

## JSON tree

The Tree view shows the JSON body as rows of `key: value`. Objects show their size as `{3 keys}`, arrays as `[80000 items]`, strings are quoted and shortened to 200 characters. Values are coloured by type.

The tree is built in the background the first time you open the view, and child rows are created only when a node is expanded, so very large arrays stay usable.

| Key or gesture | Action |
| --- | --- |
| Right | Expand the selected node. |
| Left | Collapse it; on a collapsed node, select its parent. |
| Enter, double-click | Toggle the node. |

Right-click menu (acts on the selected row):

| Item | Action |
| --- | --- |
| Copy value | Strings without quotes; objects and arrays as indented JSON; other values as JSON. |
| Copy key | The property name or `[index]`. |
| Copy JSONPath | The exact path, for example `$.items[3]['odd key']`. |
| Filter by this path | Opens the JSONPath filter with this path. |
| Expand all children | Expands the node and its descendants, creating at most 5,000 nodes; deeper levels stay collapsed. |
| Collapse | Collapses the node and everything under it. |

## Headers

The Headers tab lists name and value. The **Filter headers** box keeps rows whose name or value contains the text (case-insensitive). **Copy all** copies the shown headers as `Name: Value` lines. The right-click menu has **Copy row** (Ctrl+C, the selected rows) and **Copy all**.

## Cookies

The Cookies tab lists the cookies from this response's `Set-Cookie` headers with the columns Name, Value, Domain, Path, Expires, HttpOnly, Secure and SameSite. A `Max-Age` attribute without `Expires` shows as `in <n> s`. To see and edit the cookies stored for later requests, see [Cookies](cookies.md).

## Tests

The Tests tab lists every `pm.test(…)` result with a pass or fail icon; failed tests show the error after the name. The drop-down at the top shows **All**, **Passed** or **Failed**. With no tests the tab says "No tests ran. Add pm.test(…) calls to the request's test script." See [Scripts](scripts.md) and the [pm API reference](pm-api.md).

## Console

The Console tab shows the lines written by `console.log`, `console.info`, `console.warn`, `console.error` and `console.debug` in the request's pre-request and post-response scripts, in order. Lines from `info`, `warn` and `error` are prefixed with the level and coloured. **Copy** copies every line; **Clear** empties the list.

The same lines appear in the **Console** panel (View > Panels > Console), which follows the selected tab.

## Shortcuts

These defaults work while focus is inside the response pane. They can be changed in Preferences (see [Keyboard shortcuts](keyboard-shortcuts.md)).

| Shortcut | Action |
| --- | --- |
| Ctrl+F | Find in the response body |
| Ctrl+Shift+F | JSONPath filter |
| Ctrl+Alt+1 … Ctrl+Alt+4 | Body: Pretty, Raw, Tree, Preview |
| Ctrl+Shift+H | Response history |
| Ctrl+Shift+Y | Copy response body |
