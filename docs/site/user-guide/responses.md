# Response viewer

When you send an HTTP or GraphQL request, the response appears in the response pane of the request tab. Before the first send, the pane says "Send a request to see the response (Ctrl+Enter)." and offers a **Response history** button that loads the newest recorded response of the request (see [Response history](response-history.md)).

While a request is in flight the pane shows a progress ring with a **Cancel** button.

## Header bar

| Item | What it shows |
| --- | --- |
| Status pill | Status code and reason phrase, for example `200 OK`. A failed send with no response shows `Error`, a send you cancelled `Cancelled` (in a neutral colour). The colour follows the class: 2xx success, 3xx attention, 4xx caution, everything else critical. |
| Time | Total time: milliseconds under a second (`850 ms`), seconds from there on (`1.25 s`). Left out when there is no response. The tooltip splits it into time to first byte, download and total when the first-byte time was measured. |
| Size | Body plus headers. The tooltip lists the body and header sizes separately. Left out when there is no response. |
| History dropdown | `Latest` or the time of the past response being viewed. Opens the list of recorded responses (see [Response history](response-history.md)). |
| Transformed by script | Shown when a post-response script changed the response with `pf.response.setBody`, its headers or `setStatus`. The status, headers and body show the changed response. The toggle next to the badge shows the original response as received (the badge then reads **Original response**); toggle it again to go back. |

If the send failed, the error message appears in red above the tabs, with a hint of what to check when one applies. With no response (a failed or cancelled send), or a response without a body, the **Body** tab says so instead of showing an empty editor.

Buttons on the right:

| Button | Action |
| --- | --- |
| JSONPath filter | Opens the [filter bar](#jsonpath-filter). Shown only for JSON bodies. |
| Copy body | Copies the body text to the clipboard. |
| Save to file… | Saves the body bytes to a file. The suggested name is `response` plus an extension for the [detected type](#how-the-type-is-detected) (`.json`, `.html`, `.xml`, `.svg`, `.pdf`, `.png`, `.jpg`, `.gif`, `.webp`, `.bmp`, `.ico`, `.txt`, otherwise `.bin`). |
| Clear response | Removes the response from the tab. |
| More actions | **Copy as JSON path**, **Open in external editor**, **Save as example**, **Response history**. |

- **Copy as JSON path** copies the JSONPath of the selected row in the Tree view, or of the value under the caret in the Pretty view (for example `$.items[2].name`).
- **Open in external editor** writes the body to a file in a `PostFree` folder under the system temp directory (`response-<date>-<time>` plus the extension) and opens it with the default application. JSON bodies are written pretty-printed. These temporary copies are deleted when PostFree exits (a file another app still has open stays).
- **Save as example** adds the response (status, headers, body) to the request's **Examples** tab. Saved examples are what [mock servers](mocks.md) return.

The request's send menu also has **Send and download**, which sends the request and then asks where to save the response body.

## Sections

The response has up to seven tabs. Counts appear in the tab headers when there is something to count.

| Tab | Content |
| --- | --- |
| Body | The body, in up to five views (below). |
| Headers | Response headers (`Headers 12`). |
| Cookies | Cookies set by this response (`Cookies 2`). |
| Tests | Test results (`Tests 3/4` = 3 of 4 passed). |
| Console | Output of `console.*` calls in the request's scripts. |
| Request | What was actually sent (see [Request](#request)). Shown only for a response you just sent. |
| History | Recorded past responses of this request. See [Response history](response-history.md). |

## Body views

The Body tab has up to five views. The view you pick is remembered, so the next response opens in the same one. Images and PDFs are remembered separately: they open in Preview until you pick another view for one of them. Visualize is the exception: it opens by itself when a script produced a visualization, and it is never carried over to the next response.

| View | Default shortcut | Content |
| --- | --- | --- |
| Pretty | Ctrl+Alt+1 | JSON is pretty-printed and highlighted. HTML, XML and SVG ([detected type](#how-the-type-is-detected)) are highlighted. Anything else is shown as received. |
| Raw | Ctrl+Alt+2 | The body as received. |
| Tree | Ctrl+Alt+3 | A JSON tree (see [JSON tree](#json-tree)). Shows "Not JSON: …" when the body doesn't parse. |
| Preview | Ctrl+Alt+4 | Images, HTML pages, PDFs, and SVG or other binary bodies (see [Preview](#preview)). The tab is hidden when there is nothing to preview (JSON, XML, text). |
| Visualize | Ctrl+Alt+5 | The HTML a script set with `pf.visualizer.set` (see [Visualize](#visualize)). Shown only when there is one. |

Pretty, Raw and Tree are read-only editors.

### Preview

What Preview shows depends on the detected type of the body. The tab's tooltip names it, for example "Detected: PDF document (Content-Type: application/octet-stream)".

| Type | Preview |
| --- | --- |
| Image (PNG, JPEG, GIF, WebP, BMP, ICO, and other `image/*` the platform decodes) | The image at its pixel size, with the size above it. Opens in Preview automatically. |
| PDF | The pages, rendered as they scroll into view, with the page count, zoom out / in, **Fit width** (the default) and **100%**. Opens in Preview automatically. |
| HTML | The page, drawn without running scripts (see below). |
| SVG | Not drawn in the app: **Open in browser** shows it; Pretty shows the markup. |
| Other binary data | The size, with **Save to file…** and **Open externally**. |

Every Preview has a button that opens the body in its default app: **Open in browser** for HTML and SVG, **Open externally** for the rest. It writes the same temporary copy as **Open in external editor**; an HTML copy gets a `<base>` tag for the request URL, so the browser resolves the page's relative styles, scripts and images.

HTML is rendered by a built-in HTML and CSS engine, not a browser, and nothing on the page can run or reach your workspace:

- No JavaScript: `<script>` elements are removed, as are frames, `<object>` and `<embed>`.
- Only images and stylesheets are loaded from the network: `http` and `https` URLs, relative ones resolved against the request URL. That means up to 64 images of at most 5 MB each, and up to 16 stylesheets of at most 1 MB each. They are fetched without your cookies, auth or proxy settings, each within 15 seconds, and the page is laid out again when they arrive.
- Inline `data:` images show too, and so do the page's own `<style>` blocks.
- Linked stylesheets (`<link rel="stylesheet">`) apply once downloaded; ones for `media="print"` only are skipped. An `@import` inside a linked stylesheet is followed one level deep; deeper `@import` rules, and `@import` in the page's `<style>` blocks, are ignored.
- `file:` URLs are never loaded.
- Links open in your browser; links to `#anchors` scroll the page.
- Layout happens in the background, so a large page appears after a moment without freezing the window. When images or stylesheets arrive, or the pane is resized, the page is laid out again at the same scroll position; a new response starts at the top. Pages over 4 MB are not drawn: the view offers **Open in browser**.

The preview understands CSS variables, `rem` sizes, `hsl()` colours and the `background` shorthand. Flexbox and grid layouts show as blocks stacked top to bottom, centring with `margin: auto` is not applied, and web fonts and SVG images are not drawn, so a page can look plainer than in a browser. You can select text and copy it with Ctrl+C.

Zoom the page with the zoom out / in buttons above it, or with Ctrl+mouse wheel. The percentage between the buttons shows the zoom; click it to go back to 100%. While the page has focus, Ctrl+=, Ctrl+- and Ctrl+0 zoom in, zoom out and reset (there they take over from the window's own zoom). The page is laid out again for the new width once you stop zooming, and the zoom you pick carries over to the next HTML response.

The page's right-click menu has **Copy** (the selected text), **Reload images and styles** (fetches them again, for example after one failed or timed out) and **Reset zoom**.

There is no find in the HTML preview. Ctrl+F switches to Pretty, which searches the page's markup.

### Visualize

A test script can turn the response into its own HTML page with `pf.visualizer.set(template, data)` (see the [pf API reference](pf-api.md)). When it does, the Body tab gets a **Visualize** view, and it opens there. The HTML is drawn by the same engine as the HTML [Preview](#preview), with the same rules: scripts are removed, and images and stylesheets load from `http(s)` URLs, relative ones resolved against the request URL. Zoom works the same way.

### How the type is detected

The type comes from the `Content-Type` header, checked against the first bytes of the body:

- A file signature in the body wins over the header: `%PDF-` is a PDF, and PNG, JPEG, GIF and WebP signatures are images, even when the server says `application/octet-stream` or `text/plain`. BMP and ICO signatures count only when the header is missing, generic or an image type.
- A specific header is trusted: JSON (`application/json`, `+json`), XML (`+xml`, `text/xml`), HTML (`text/html`, `application/xhtml+xml`), SVG (`image/svg+xml`), `application/pdf`, `image/*`.
- With no header, a generic one (`application/octet-stream`) or `text/plain`, the body decides: `<!doctype html` or `<html` is HTML, `<svg` (also after an XML declaration) is SVG, other markup is XML, `{` or `[` is JSON, text is text, and NUL bytes or many control characters make it binary data.

### Folding

The Pretty view and the filter result can fold blocks. For JSON, every `{ }` or `[ ]` block that spans more than one line gets a fold marker. XML and HTML bodies fold by element. In very large JSON documents only the 20,000 outermost blocks are foldable.

### Long lines and large bodies

- Lines longer than 1,024 characters are broken for display, so a minified multi-megabyte body on one line stays responsive. Only the display is affected: copying, saving, scripts and **Save as example** use the original body.
- Bodies over 2 MB (Preferences > Requests > Format responses up to) are shown raw and unhighlighted, with the note "Large response (size): shown raw." and a **Format anyway** button that pretty-prints and highlights them in the background. The Tree view and the JSONPath filter work on large bodies without this step.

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

![A JSONPath filter over a JSON response, showing only the matching values](../images/user-guide/response-filter.png)

## JSON tree

![A JSON response shown as a tree of keys and values](../images/user-guide/response-tree.png)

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

The Headers tab lists name and value. The **Filter headers** box keeps rows whose name or value contains the text (case-insensitive). **Copy all** copies the shown headers as `Name: Value` lines. The right-click menu has **Copy row** (Ctrl+C, the selected rows), **Copy value**, **Copy name** and **Copy all**.

## Cookies

The Cookies tab lists the cookies from this response's `Set-Cookie` headers with the columns Name, Value, Domain, Path, Expires, HttpOnly, Secure and SameSite. A `Max-Age` attribute without `Expires` shows as `in <n> s`. To see and edit the cookies stored for later requests, see [Cookies](cookies.md).

## Tests

The Tests tab lists every `pf.test(…)` result with a pass or fail icon; failed tests show the error after the name. The drop-down at the top shows **All**, **Passed** or **Failed**. With no tests the tab says "No tests ran. Add pf.test(…) calls to the request's test script." See [Scripts](scripts.md) and the [pf API reference](pf-api.md).

## Console

The Console tab shows the lines written by `console.log`, `console.info`, `console.warn`, `console.error` and `console.debug` in the request's pre-request and post-response scripts, in order. Lines from `info`, `warn` and `error` are prefixed with the level and coloured. **Copy** copies every line; **Clear** empties the list.

The **Console** panel (View > Panels > Console) shows these lines too, with every request the workspace sent in the session. See [Console](console.md).

## Request

The Request tab shows the request as it was sent, after variables, auth and default headers were applied:

- The method and the URL, for example `POST https://api.example.com/items`.
- The headers that were sent, as a table.
- The body, when there was a text body, read-only. JSON is pretty-printed. Bodies over 64 KB are not kept.

Answers to secret `{{$prompt}}` fields are masked here, as everywhere else. The tab appears only for a response you just sent. Past responses from the history, and responses restored when PostFree starts, don't record what was sent.

## Shortcuts

These defaults work while focus is inside the response pane. They can be changed in Preferences (see [Keyboard shortcuts](keyboard-shortcuts.md)).

| Shortcut | Action |
| --- | --- |
| Ctrl+F | Find in the response body |
| Ctrl+Shift+F | JSONPath filter |
| Ctrl+Alt+1 … Ctrl+Alt+5 | Body: Pretty, Raw, Tree, Preview, Visualize |
| Ctrl+=, Ctrl+-, Ctrl+0 | HTML preview: zoom in, zoom out, actual size (while the page has focus) |
| Ctrl+Shift+H | Response history |
| Ctrl+Shift+Y | Copy response body |
