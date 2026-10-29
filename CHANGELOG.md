# Changelog

All notable changes to PostFree are recorded here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and versions follow [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

Add each user-visible change under **Unreleased**. To release, rename that section to `[x.y.z] - YYYY-MM-DD`, add a new empty **Unreleased** above it, update the links at the bottom, commit, then publish a GitHub Release tagged `vx.y.z`: the Release workflow builds the packages, attaches them, and uses this file's section for that version as the release description.

## [Unreleased]

### Added

- **Socket.IO requests:** connect to Socket.IO v2, v3 and v4 servers over WebSocket with the usual params, headers, auth, cookies and variables; join a namespace with an optional JSON auth payload; emit events with JSON or text arguments, with or without an ack; watch sent and received events and acks in a live, filterable log with pretty-printed JSON; choose which events to show with listeners; optional reconnect with exponential backoff.
- **MQTT requests:** connect to a broker over `mqtt://`, `mqtts://`, `ws://` or `wss://` (MQTT 3.1.1 or 5, client ID, clean start, keep-alive, last will, Basic auth credentials, certificate and proxy settings), manage subscriptions while connected, publish with QoS, retain and MQTT 5 content type and user properties, and watch messages live in a filterable log with direction, topic, QoS and retain badges, pretty-printed JSON or hex payloads and MQTT 5 properties; optional automatic reconnect with exponential backoff that subscribes again.
- **Server-sent events (SSE) requests:** connect to a `text/event-stream` endpoint (GET, or POST with a body, with the usual headers, auth and variables) and watch events arrive live in a filterable list with time, type, ID and pretty-printed JSON data; copy and clear; optional automatic reconnect that honours the server's `retry` delay and resumes with `Last-Event-ID`.
- MIT license for the whole project (desktop app, Core library and collaboration server), and third-party notices for every bundled component, shown from **Help > About > Licenses**.
- Scripts: more of Postman's `pm.request`: `pm.request.url` is a URL object with `query` (get, has, add, upsert, remove, each, toObject), `update()` and `getQueryString()`; the body exposes `urlencoded`, `formdata`, `graphql` and `update()`; `pm.request.auth` reads and sets the type and parameters of basic, bearer, API key and the other auth types.
- Scripts: `pm.sendRequest` accepts Postman's body shapes (raw, urlencoded, formdata, graphql), an `auth` and a per-call `timeout`, and returns a promise when called without a callback.
- Scripts: post-response scripts can change the response with `pm.response.setBody`, `pm.response.setStatus` and `pm.response.headers` (add, upsert, remove); later steps see the change and the response as received is kept.
- Scripts: `pm.visualizer.set(template, data)` renders a Handlebars-style template (`{{value}}`, `{{{html}}}`, `#each`, `#if`/`else`, `#unless`, `#with`) to HTML; `pm.visualizer.clear()` removes it.
- Each send records the request as sent: method, final headers (auth, cookies, content headers included) and the body text up to 64 KB, with secret prompt answers masked.
- HTML preview loads the page's linked stylesheets (and their `@import`s, one level), with the same isolated client and size, count and time limits as images; `file:` is never loaded.
- HTML preview zoom: buttons with a percentage readout, Ctrl+mouse wheel, and Ctrl+= / Ctrl+- / Ctrl+0 while the page has focus.
- HTML preview right-click menu: **Copy**, **Reload images and styles**, **Reset zoom**.
- **Visualize** body view (Ctrl+Alt+5) for HTML set by `pm.visualizer.set`, opened automatically when a script produces one.
- **Transformed by script** badge when a post-response script changed the response, with a toggle to view the original status, headers and body.
- **Request** response section showing what was actually sent: method and URL, headers, and the text body.
- Scripts can upload files, as in Postman: file parts in `pm.sendRequest` form data (`{ key, type: 'file', src }`) and file bodies (`{ mode: 'file', file: { src } }`); `pm.request.body.formdata` can add file parts and re-point them, and `pm.request.body.file` sets a file body. Relative paths resolve against the workspace folder. Files outside it need the new **Allow files outside the workspace** setting (Preferences > Scripting, off by default). `.postfree`, `.git` and the app data folder are never readable, links are followed before checking, and monitors on the server can't use files.
- **Sample requests** (**Help > Add sample requests**, or the button on an empty workspace home): a ready-to-send collection covering methods and bodies, auth, response types, chained requests, request and response transforms, the visualizer, `pm.sendRequest` and GraphQL.

### Changed

- The HTML preview keeps its scroll position when the page is laid out again (images or stylesheets arriving, a resize); a new response still starts at the top.
- The server's Docker image no longer includes the EF Core design-time tools and the C# compiler they pull in.
- SSE auto-reconnect backs off: each failed attempt doubles the wait (from the server's `retry` delay, up to 60 s, with random jitter), the count starts again once a reconnect opens the stream, and the event list says when the next attempt is due ("Reconnecting in 12 s (attempt 4)…").
- Scripts: `pm.request.body.mode` uses Postman's names `urlencoded` and `file` (was `formurlencoded` and `binary`; the old names are still accepted when assigned).
- Scripts: `pm.request` and `pm.response` are prepared only when a script uses them, so scripts that only work with variables or tests run faster. A leftover raw text no longer switches a body without a mode to raw when a script reads the request.
- Documentation site restyled: a landing page with feature and guide cards, brand colours in light and dark themes, a clearer sidebar with the current page highlighted, previous/next cards, a GitHub link in the header and a license footer.

### Fixed

- Server-hosted monitors no longer send a request's file body or file form parts: those paths name files on the server, so the request now fails with a clear error instead of uploading them.

## [0.1.0] - 2026-10-28

The first release: a fast, offline-first API client for Windows, macOS and Linux, with an optional self-hosted collaboration server. A workspace is a plain git repo of JSON files. No account, no cloud, no lock-in.

### Added

- **Requests:** HTTP, GraphQL, WebSocket and gRPC; every common body type; Basic, Bearer, API key, Digest, NTLM and OAuth 2.0 auth; `{{variables}}` from globals, collections, environments and data files; cookie jar; code snippets (cURL, C#, JavaScript, Python, HTTPie).
- **Responses:** Pretty, Raw, Tree and Preview (HTML, PDF) views, a JSONPath filter, response history and side-by-side compare.
- **Examples:** an editable body with Tree, Headers and Schema tabs. Per-status JSON response schemas can be inferred from an example, and every example is checked against its schema.
- **Scripting and testing:** Postman-style `pm.*` pre-request and test scripts, a collection runner with iterations and data files, a local mock server (bodies fill `{{request.*}}` placeholders), and monitors.
- **Git built in:** Source Control pane, history graph, readable per-field diffs, branches, merge, stashes, tags, cherry-pick, revert and pull requests.
- **Import / export:** import Postman, Insomnia, OpenAPI and cURL; export any selection as Postman, OpenAPI, Insomnia, HAR, an HTTP file or a cURL script.
- **Collaboration server (optional, Docker):** shared workspaces with Viewer / Editor / Owner roles, invites, realtime presence, hosted mocks and server-side monitors.
- **MCP server (off by default):** local MCP clients can list, create and send the open workspace's requests.
- Self-contained packages for Windows (installer and portable exe), macOS (Apple Silicon `.dmg` / `.zip`) and Linux (AppImage and tarball).

[Unreleased]: https://github.com/almesalati/PostFree/compare/v0.1.0...HEAD
[0.1.0]: https://github.com/almesalati/PostFree/releases/tag/v0.1.0
