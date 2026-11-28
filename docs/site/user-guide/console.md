# Console

The **Console** panel (View > Panels > Console, at the bottom edge) is the log of everything the workspace sent in this session, the way you would follow it in a browser's network tab. It lists:

- **Network entries**: one per request sent from a tab, the collection runner, or `pf.sendRequest` in a script (marked with a code icon). Each shows the time, method, URL, status, duration and the request it came from. Click the chevron, or double-click the row, to see the request headers and body as sent and the response headers and body as received. JSON bodies are pretty-printed; bodies over 16 KB are cut short there (the response pane keeps the whole body).
- **Script logs** from `console.log`, `info`, `debug`, `warn` and `error`, in the order they ran: pre-request lines before the request, post-response lines after it, and `pf.sendRequest` calls where they happened.
- **Failed tests** and **errors**, in red.
- **Warnings** for `{{variables}}` that were still unresolved when the request was sent.

The newest entries stay in view while the list is scrolled to its end; scroll up and it stays put. The console keeps the last 2,000 entries.

## Filtering and searching

- The toggles show or hide **network**, **logs**, **warnings** and **errors**, and turn **timestamps** on or off.
- The search box matches URLs, statuses, headers, bodies, log text and hints.
- The error and warning counts next to the toggles cover the whole console, not only what the filters show.

## Copying

Right-click an entry to copy it (with its headers and bodies), its URL or its response body. The toolbar copies every shown entry, expands or collapses every network entry, and clears the console.

## Hints

When a send fails or a response looks wrong, PostFree adds a short hint with the likely cause and what to try. The hint shows under the entry in the console and under the status in the response pane. It covers:

- **Connection errors**: nothing listening on the port, an unknown host name, TLS and certificate problems (a self-signed certificate, a name mismatch, http vs https), timeouts, connections reset by the server, and proxy failures.
- **Status codes**: 401, 403, 404, 405 (with the methods the server allows), 406, 413, 415, 429 (with `Retry-After`), 502, 503 and 504.
- **Unresolved variables**: `{{baseUrl}}` was sent as text because no selected environment, collection or globals defines it.
- **HTML instead of JSON**: the request asked for JSON (`Accept`) and got an HTML page, which is often a login page, a proxy error or the wrong base URL.

The per-request **Console** tab of the response pane still shows only that request's script lines. See [Responses](responses.md#console).
