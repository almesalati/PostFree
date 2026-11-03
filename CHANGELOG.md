# Changelog

All notable changes to PostFree are recorded here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and versions follow [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

Add each user-visible change under **Unreleased**. To release, rename that section to `[x.y.z] - YYYY-MM-DD`, add a new empty **Unreleased** above it, update the links at the bottom, commit, then publish a GitHub Release tagged `vx.y.z`: the Release workflow builds the packages, attaches them, and uses this file's section for that version as the release description.

## [Unreleased]

### Added

- SQL results grid: **Load full value** (right-click menu and value viewer) reads a value cut at 256 KB again whole by its row's key, when the column comes from a table whose primary key (or SQLite `rowid`) is in the result; otherwise the viewer says why. Screen readers see the grid as a data grid (row and column counts, column headers with types, the cells in view, the focused cell's value read as you move), and the keyboard gains `Ctrl+Arrow`, `Shift+F10` and Tab out of the last column.
- SQL GUIDs: `uuid`, `guid` and `uniqueidentifier` columns, and 16-byte BLOB ids, show, copy, export, sort and filter as GUID text; the data editor's **Set new UUID** (`Ctrl+Shift+U`) fills the selected cells of a UUID column.

- **Ctrl+PageDown** / **Ctrl+PageUp** go to the next / previous tab in tab order, wrapping around (Ctrl+Tab keeps the most-recently-used order); both can be rebound in Keyboard preferences.
- Developer tools: the input and output of a tool and of a recipe are code editors with JSON and XML syntax highlighting (picked from the text), line numbers, find (Ctrl+F) and folding-free word wrap.
- **Rack builder** in the infrastructure rack view: **New rack**, drag a device to another unit or rack, drag hardware from **Not in a rack** onto a unit (a dashed outline shows where it lands and turns red where it doesn't fit), double-click an empty unit to add a device there, and right-click for **Add hardware at U…**, **Edit** and **Remove from rack**; every move is saved to the item's file at once.
- **Variable autocomplete in every input that takes `{{variables}}`** (URL, params, headers, auth, form fields, the request body and message editors): **Ctrl+Space** inserts a `{{name}}` at the caret, typing `{{` suggests names as you type, with fake data and the `infra.` submenu; ↑/↓ pick, Enter or Tab accept.
- **`pm.tools`** in scripts: `find(query)` and `options(toolId)` to discover tools and their options, autocomplete of tool ids in `run`, `result` and `options`, and shortcuts `hex`, `url`, `html`, `formatJson`, `minifyJson`, `jsonPath`, `jsonToYaml`, `yamlToJson`, `csvToJson`, `jsonToCsv`, `xmlToJson`, `jsonToXml` and `case` (JSON inputs take a string or a value; JSON outputs come back parsed).
- **Network home** tab (**Tools > Network > Network home**): this computer's status (online, address, adapter, gateway, DNS) and live traffic chart, a **Check a host** box (Enter pings it; **Connect** opens the TCP console, **Ports**, **TLS**, **Check all**, **Monitor**) with recent hosts, and a tile per network tool.
- **Host monitor** tab: check many remote hosts at once (one per line or comma separated; `host`, `host:port` or a URL): ping, the service port and, on 443, the certificate's expiry and trust; **Check now** or **Start monitoring** every 5 s to 5 min, with each host's state (up, degraded, down), latency, average, min, max and loss, a latency chart of the last 60 checks, a slow threshold, and an events log of every state change. The list is kept between sessions.
- **Traffic & connections** tab: live download and upload of all adapters together and of each one (charts of the last two minutes, peaks, totals since opened, packets per second, link speed, errors and discards), pause, and this computer's TCP connections and TCP/UDP listeners with counts by state and a filter.
- Developer tools open on a **Home** tab: pinned and recent tools, and a card per category with its tool count and first tools (a card opens the category); the last tool used is one click away on the **Tool** tab. The Tools tab's **Network** list adds Network home, Host monitor and Traffic & connections.
- **Network overview** adapter cards show live download and upload with a two-minute chart.
- **Infrastructure inventory** home: a card per category (hardware, systems, services with how many are up and down, networks) that filters the list, column headers, a right-click menu on an item (**Open**, **Ping and check** its address in Ping & ports, **Add to Host monitor**, **Duplicate**, **Delete**), and **Add hardware**, **Import from a network scan** and **Import YAML** on the empty inventory.
- The sidebar **Network** pane has a **Ping a host or IP** box (Enter pings it in Ping & ports, the plug button opens a TCP console) and a live traffic line and chart in its status card.
- **Databases (SQL client)** for PostgreSQL and SQLite (sidebar **Databases** tab, `Ctrl+Alt+D`; Workspace > **Databases**):
  - **Connections, groups and saved queries** are workspace files under `databases/`, synced with git and live collaboration. Passwords and SSL key passphrases stay in `.postfree/`. Any connection field may use `{{variables}}` of the active environment. The **New connection** dialog has **Test connection**, the SSL mode, a file picker and **Create new** for SQLite, and **Advanced** settings in a property grid: timeouts, keepalive, search path, SSL certificate files, pooling, statement timeout, rows per fetch, confirmation of destructive statements, and SQLite pragmas.
  - **Explorer** that reads the server only as you expand it: databases, schemas, tables, views, materialized views, functions, sequences, indexes, triggers, types and columns. It has a filter and right-click actions: new query, view data, properties, generate DDL, refresh, copy name, and drop (with confirmation). Drag connections between groups.
  - **Query tabs** with SQL highlighting and schema-aware autocomplete: tables, aliases' columns, schemas, functions and keywords, as you type and on `Ctrl+Space`. `Ctrl+Enter` runs the selection or the statement at the caret; you can also run all, cancel, and get several result sets. Messages and server notices show with row counts and timing, and the caret jumps to an error. Also: fetch more, local query history, saved queries, and a formatter.
  - **Autocomplete that follows the query's structure:** CTEs (`WITH` / `WITH RECURSIVE`) are offered as tables with their columns, derived tables `(SELECT …) AS sub` offer the subquery's columns, a subquery sees its own tables and the outer aliases, and `INSERT INTO t (…)`, `UPDATE … SET`, `DELETE … USING`, `JOIN … USING (…)` and `RETURNING` offer the right columns. **Format SQL** indents subqueries and CTE bodies, puts a long select list one item per line, lays out `CASE`, keeps comments and literals exactly, and gives the same text when run again.
  - **Results grid** that draws only what is in view and understands types: NULL apart from empty text, JSON with a badge, binary as its detected type and size, arrays, booleans, exact numerics, and local time for timestamps with a zone. Columns show their type, size themselves and can be resized. Sort and filter respect the types. Copy as TSV, CSV or JSON; export CSV or JSON, with JSON values nested and binary as Base64.
  - **Value viewer:** formatted JSON with a tree, highlighted XML, a hex dump with image and text previews for binary, and array items. Save a value to a file or load it from one.
  - **Table data editor** with paging, a WHERE filter and server-side sort. Edits, inserts and deletes stay pending and highlighted. **Save** shows the generated SQL and runs it in one transaction, with parameters. A table without a primary key is read-only and says why.
  - **EXPLAIN** as a tree with cost, estimated and actual rows, own time and hot spots. ANALYZE runs inside a transaction that is rolled back. SQLite shows its query plan.
  - **Object properties** in a read-only property grid (owner, size, row estimate, tablespace, options, comment), with columns, constraints and indexes, and the generated `CREATE` script.
  - **PostgreSQL server dashboard:** sessions you can filter, cancel or terminate; locks; database sizes; and transactions per second and connections as sparklines that refresh while the tab shows.
  - **Preferences > SQL:** the NULL text, date and time format, cell preview length, the data editor's page size, autocomplete, and keyword case for Format.
- **`pm.sql.query(connection, sql, params?)`** in scripts: one read-only statement against a workspace connection, with rows returned as objects (at most 1,000). Read-only is enforced by the database: a read-only transaction on PostgreSQL, a read-only file with `PRAGMA query_only` on SQLite.
- Query tabs ask before closing when they hold unsaved text (**Save** names a new saved query; cancelling the name keeps the tab), and database tabs (queries with their unsaved text, table data, object properties, dashboards) come back when the workspace reopens.
- **Auto-commit** connection setting (Advanced > Behaviour): off, a query tab's run opens a transaction that stays open; the toolbar shows **Transaction open** with **Commit** and **Roll back** whenever the tab is inside one (also after your own `BEGIN`).
- **Run alone** on a result cut short because more statements followed it: the statement runs by itself so **Fetch more** pages through all of its rows.
- **Query plans as a diagram**: data flows from the scans into the result, a card per node with its own time or cost share and actual vs estimated rows, warmer and thicker where the work and rows are, the selected node's details beside it; pan, zoom, fit and arrow keys to walk it. The indented tree is one click away.
- Database actions in the explorer's menu: **New table…** (a template keyed by a database-made UUID), **New schema…**, **New database…**, **Maintenance** (vacuum, analyze, reindex; integrity check and optimize on SQLite), **Back up file…** (SQLite), **Copy connection URL** (never the password) and **Drop database…** (type the name to confirm).
- GUID keys in the data editor: a GUID typed into a SQLite column that keeps GUIDs as 16-byte BLOBs is written as bytes, so it still matches; PostgreSQL `uuid` keys are cast as before. Format SQL can keep keywords as typed (Preferences > SQL > Format keywords as: Keep).

### Changed

- Script autocomplete lists the infrastructure inventory's values as a submenu: one **infra.** entry, then one per item, then its fields (accepting a level opens the next), instead of every `infra.*` name in one long list.
- Object properties leave out the facts the engine doesn't report (SQLite has no owner, sizes or tablespace) instead of blank rows; the connection dialog's body scrolls with **Advanced** open, keeping Save and Cancel in view.

### Fixed

- SQL query results sized their columns before the first rows arrived, cutting text and JSON to the header's width: columns now widen to the first 100 rows (up to about 40 characters, the rest on hover), never shrink one you resized, and a double-click on a header's edge fits the column.
- Variables set by scripts were lost: `pm.globals.set` and `pm.collectionVariables.set` now keep their value for later requests (as local current values, like `pm.environment.set`), `pm.environment.set` works with no environment selected, and **Send with environment** keeps the script's changes to that environment.
- **Explain analyze** failed inside an open transaction; it now rolls back to a savepoint there, keeping the rest of the transaction.

## [0.2.1] - 2026-10-29

Network tools for diagnosing remote hosts: ping, a telnet-style TCP console, TCP and UDP port scans, TLS certificate checks, DNS record lookups, whois and a continuous traceroute (MTR); VLANs tagged by the access point or switch can be recorded, and the LAN scan finds slow and routed devices.

### Added

- **Ping & ports** network tab (**Tools > Network**, and **Ping & ports** on a device in Devices & map): ping with live replies, loss, min/avg/max, jitter and TTL (a count or continuous, interval, size, don't-fragment); a telnet-style TCP connection that shows a service's banner and sends what you type; a port scan of the common ports or any list and ranges (open, closed, no answer); and a TLS certificate check (protocol, cipher, ALPN, subject, issuer, names, chain, expiry and why it isn't trusted). **Check all** runs ping, scan and TLS together. The port scan also does **UDP**: a request each service understands (DNS, NTP, SNMP, NetBIOS, SSDP, mDNS, TFTP, STUN), so answering ports show as open.
- **DNS & route:** **DNS lookup** of A, AAAA, CNAME, MX, NS, TXT, SOA, SRV, CAA and PTR records (or all at once) against this computer's DNS server or any other, repeated over TCP when the answer is too big for UDP; **Whois** for domains and IP addresses (IANA, then the registry and registrar it points to) with registrar, dates, status, name servers, network, organisation and abuse contact picked out; and **Route quality (MTR)**, a traceroute that keeps going with loss, last, average, best and worst time per hop.
- **Devices & map:** the subnet list offers the infrastructure inventory's networks (other VLANs and sites, scanned through the router) and **Local and inventory networks**; a custom target takes several subnets and ranges separated by commas. Devices outside the local subnets get a "routed" segment per /24 on the map.
- **VLANs & segments:** **Set VLAN** records the VLAN id of a segment the computer can't see tagged (Wi-Fi, where the access point tags each SSID, or an access switch port) on that subnet's network in the infrastructure inventory.

### Fixed

- Devices & map missed devices that answer slowly, such as phones and smart-home devices in Wi-Fi power save: addresses that stay silent get a second, longer ping, and the ARP cache is read after it, so late answers count.
- A Wi-Fi network (or a cable on an access port) that is tagged upstream showed as untagged in VLANs & segments and on the map even when the infrastructure inventory had its subnet and VLAN id; it now shows as that VLAN.

## [0.2.0] - 2026-10-29

Developer tools, network tools and an infrastructure inventory: over 70 offline encoding, crypto, security, data and web tools in the app and in scripts (CryptoJS, lodash, moment, uuid, `pm.crypto`, `pm.tools`), network diagnostics with a LAN scanner and an interactive network map, a git-versioned inventory of your hardware, systems and services, a console panel, an optional bring-your-own-key assistant, and Socket.IO, MQTT and SSE requests.

### Added

- **Infrastructure inventory:** document hardware (servers, switches, routers, firewalls, access points, NAS, desktops, laptops, UPS), systems (hosts, hypervisors, VMs, containers), services and networks in the workspace, one YAML file per item under `infrastructure/`, versioned and synced with git; an inventory tab with counts, search and filters, an editor per item, a rack view, a relationship map with pan and zoom, and a validation issues list (unknown references, duplicate IP and MAC addresses, undefined VLANs, rack overlaps, plain-text credentials); services open as HTTP requests and get up/down health checks; `{{infra.<slug>.ip}}`-style variables; YAML import and export, CSV export, and **Import from scan**: the last network scan (or a new one) merged into the hardware by MAC, then IP, with a choice between infrastructure only and all devices; Devices & map adds the devices it shows too.
- **Network tools** (**Tools > Network**, also in the command palette), each a document tab:
  - **Network overview:** every adapter with its addresses and scope badges (APIPA flagged), gateway, DNS, DHCP, MAC, MTU, speed, Wi-Fi SSID and signal, VLAN and VPN product, the default route, filters, copy, auto-refresh and a quick connectivity check.
  - **Connectivity & troubleshoot:** a layered diagnosis in plain words (link, address, gateway, DNS against public resolvers, internet, captive portal, proxy, VPN, IPv6, MTU, latency) with numbered fixes for your OS and copyable commands, then latency, jitter, loss, public IPs and captive-portal detection, with a switch for outside services.
  - **Devices & map:** a LAN scanner (ping and TCP sweep, ARP, reverse DNS, NetBIOS, mDNS and SSDP names and services, open ports, vendors from the MAC, device kinds) with live progress, filters, port checks and CSV/JSON export, and a zoomable, pannable map of the network (internet, the route as an expandable hops pill, routers, segments with device counts, devices coloured by kind with name, address and a response-time dot) whose kind legend filters the map and the list, dims what a search leaves out, scrolls to a device selected in the list, keeps its layout across rescans and exports as PNG. The device list drops the vendor, MAC and port columns when narrow. A default scan covers the networks with a gateway, so host-only virtual switches don't slow it down.
  - **VLANs & segments:** tagged VLANs and untagged, virtual, bridge and VPN segments with their adapters, subnets and devices.
  - **DNS & route:** a DNS benchmark of your servers against public resolvers, and a live traceroute.
- **Developer tools** tab (Tools > Developer tools, Ctrl+Alt+T, and every tool in the command palette): over 70 offline tools that run as you type, with a table of structured results, **Use as input**, copy, pinned favorites and recent inputs (never kept for keys, passwords and tokens). Categories:
  - **Encode:** Base64/Base64URL, URL, HTML entities, hex, Unicode escapes.
  - **Crypto:** MD5/SHA-1/SHA-2/SHA-3 hashes, HMAC, AES-GCM/CBC/CTR/ECB, ChaCha20-Poly1305 and CryptoJS-compatible passphrase encryption, RSA encrypt/decrypt, RSA and ECDSA sign/verify, key pairs, JWT decode/verify/sign, PBKDF2.
  - **Security:** certificate and CSR inspection, a live TLS inspector, self-signed certificates and CSRs, PEM ↔ JWK/JWKS ↔ DER ↔ PKCS#12, TOTP/HOTP, OAuth PKCE, and bcrypt/scrypt/Argon2id/PBKDF2 password hashes.
  - **Data:** JSON format/minify/sort, JSON ↔ YAML/XML/CSV/query string, JSONPath, JSON Schema, types from JSON for eight languages, JSON diff, timestamps.
  - **Text:** a regex tester, text diff, case conversion, line tools, statistics, escaping for nine languages.
  - **Bytes:** gzip/deflate/zlib/brotli, a hex viewer, number bases, a Unicode inspector, data URIs, file types from magic bytes, raw protobuf, MessagePack and CBOR.
  - **Web:** URL parser/builder, query strings, Set-Cookie/Cookie, User-Agent, raw headers explained (Cache-Control, Authorization, CSP, HSTS, CORS, missing security headers).
  - **Network:** DNS (optional DNS-over-HTTPS), TCP port checks, ping, IPv4/IPv6 CIDR calculator.
  - **Reference:** HTTP status codes, headers, MIME types, a CORS explainer.
  - **Generate:** UUID v4/v7, ULID, NanoID, passwords and secrets, cron explainer with next runs, lorem ipsum, fake data.
- A **Tools** button on the toolbar (Developer tools, Assistant and the network tabs). The tools list has a category strip with icons, an icon per tool and a **Network** section, and every tool is in the command palette with its category icon.
- **Tools** and **Network** sidebar panes, as tabs next to Collections and Source Control (also View > Panels). Tools: every developer tool by category, with collapsible headers, counts and a fuzzy search; a click opens it in the Developer tools tab. Network: a live status card (online, this computer's address, adapter and gateway, the public IP once a Network tab has looked it up) with refresh, the Network tabs one click away, and the devices of the last scan by kind; a click on a device opens Devices & map with it selected, and **Scan the network** starts a scan when there is none. The sidebar's tab strip shows icons, with the selected pane's title. The Tools pane starts with the pinned and recently used tools; the Network pane colours device kinds like the map, and unnamed devices show what they are instead of their address twice.
- Smart input: a pasted JWT, Base64, timestamp, certificate, key, `otpauth://` URI, data URI, gzip payload, URL, JSON, YAML or XML is recognized and the matching tools are offered. **Open in Developer tools** on any code editor's selection opens it on the right tool.
- Tool **recipes**: chain tools (for example Base64 decode → decompress → format JSON) with each step's output, time and error shown, recomputed as you type; recipes can be saved.
- Scripts: `pm.tools` runs the offline developer tools (`pm.tools.run(id, input, options)`, `result`, `list`, and `totp`, `base64`, `gzip`, `gunzip`, `timestamp` shortcuts).
- `{{$totp secret}}` dynamic variable: the current TOTP code for a base32 secret or an `otpauth://` URI.
- **Workspaces home** (Workspace > All workspaces, the toolbar's workspace menu, or **All workspaces** on a workspace's home): every workspace you've opened as a card with its name, folder, collection, request and environment counts, when it last changed, and open and shared badges, with search. A card opens the workspace on its collections home; right-click to show the folder or remove it from the list. Esc goes back. The start page is the same view, and up to 100 workspaces are remembered (the recent menu still shows 10).
- **Console panel** (View > Panels > Console): every request of the session in order, sent from tabs, the collection runner or `pm.sendRequest`, with method, URL, status, time and the request it came from. Rows expand to the headers and bodies as sent and received, and script logs, failed tests, errors and unresolved-variable warnings sit in between. Toggles filter network, logs, warnings and errors; search covers URLs, headers and bodies; timestamps can be turned off; entries can be copied; the newest entry stays in view.
- Hints for failed and suspicious sends, in the response pane and the console: nothing listening on the port, unknown hosts, untrusted or mismatched certificates, timeouts, resets, proxies, `{{variables}}` left unresolved, 401/403/404/405/415/429/5xx with what to check, and HTML returned where JSON was asked for. TLS errors now name the cause (for example `UntrustedRoot`) instead of "see inner exception".
- **Generate tests from this response** (response **More actions**): a new post-response step checking the status, a response-time budget, the content type and the JSON body's shape, all offline.
- JSON tree **Save as variable…**: a post-response line keeps the value in the active environment (set right away too) or a collection variable on every send; **Add test for this value** adds a test for it.
- **Assistant** tab (Tools > Assistant, off until set up): write tests from a response, explain a response or error, write a pre-request script, create a request from a description, or chat, using a model you choose: any OpenAI-compatible server (OpenAI, Ollama, LM Studio, OpenRouter, gateways) or the Anthropic API. Generated scripts become new script steps and generated requests new requests. Replies stream in and can be stopped. Secrets in headers, query, auth, cookies and bodies are masked, `{{variables}}` are never resolved, scripts are never sent, and bodies are cut to 16 KB. The API key is kept in the OS keyring (DPAPI on Windows).
- **Socket.IO requests:** connect to Socket.IO v2, v3 and v4 servers over WebSocket with the usual params, headers, auth, cookies and variables; join a namespace with an optional JSON auth payload; emit events with JSON or text arguments, with or without an ack; watch sent and received events and acks in a live, filterable log with pretty-printed JSON; choose which events to show with listeners; optional reconnect with exponential backoff.
- **MQTT requests:** connect to a broker over `mqtt://`, `mqtts://`, `ws://` or `wss://` (MQTT 3.1.1 or 5, client ID, clean start, keep-alive, last will, Basic auth credentials, certificate and proxy settings), manage subscriptions while connected, publish with QoS, retain and MQTT 5 content type and user properties, and watch messages live in a filterable log with direction, topic, QoS and retain badges, pretty-printed JSON or hex payloads and MQTT 5 properties; optional automatic reconnect with exponential backoff that subscribes again.
- **Server-sent events (SSE) requests:** connect to a `text/event-stream` endpoint (GET, or POST with a body, with the usual headers, auth and variables) and watch events arrive live in a filterable list with time, type, ID and pretty-printed JSON data; copy and clear; optional automatic reconnect that honours the server's `retry` delay and resumes with `Last-Event-ID`.
- MIT license for the whole project (desktop app, Core library and collaboration server), and third-party notices for every bundled component, shown from **Help > About > Licenses**.
- Scripts: more of Postman's `pm.request`: `pm.request.url` is a URL object with `query` (get, has, add, upsert, remove, each, toObject), `update()` and `getQueryString()`; the body exposes `urlencoded`, `formdata`, `graphql` and `update()`; `pm.request.auth` reads and sets the type and parameters of basic, bearer, API key and the other auth types.
- Scripts: `pm.sendRequest` accepts Postman's body shapes (raw, urlencoded, formdata, graphql), an `auth` and a per-call `timeout`, and returns a promise when called without a callback.
- Scripts: post-response scripts can change the response with `pm.response.setBody`, `pm.response.setStatus` and `pm.response.headers` (add, upsert, remove); later steps see the change and the response as received is kept.
- Scripts: `CryptoJS` (global and `require('crypto-js')`), compatible with crypto-js output: WordArray, Hex/Base64/Base64url/Utf8/Latin1/Utf16 encoders, MD5 and SHA-1/256/384/512, HMAC, PBKDF2, and AES with a passphrase (OpenSSL format) or a key and IV in CBC, ECB or CTR mode.
- Scripts: `require` for `crypto-js`, `lodash` (also the `_` global), `moment`, `uuid`, `atob` and `btoa`, as built-in subsets that load on first use; other names fail with the list of available ones.
- Scripts: `pm.crypto` for hashes (including SHA-3), HMAC, AES-GCM, RSA encryption and signatures (OAEP, PKCS#1 v1.5, PSS), ECDSA, JWT sign/decode/verify (HS, RS, PS and ES algorithms) and random bytes and UUIDs.
- Script editor completion for `CryptoJS`, `_`, `require` and `pm.crypto`.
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

[Unreleased]: https://github.com/almesalati/PostFree/compare/v0.2.1...HEAD
[0.2.1]: https://github.com/almesalati/PostFree/compare/v0.2.0...v0.2.1
[0.2.0]: https://github.com/almesalati/PostFree/compare/v0.1.0...v0.2.0
[0.1.0]: https://github.com/almesalati/PostFree/releases/tag/v0.1.0
