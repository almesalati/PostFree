# Developer tools

**Tools > Developer tools** (Ctrl+Alt+T) opens a tab of everyday developer utilities: encoders, hashes and ciphers, JWTs, certificates and keys, data converters, text tools and binary decoders. Everything runs on your computer. Only the network tools reach out, and only to the host you give them.

## Using a tool

![The Home page of Developer tools: the list of tools on the left and a card for each category](../images/user-guide/developer-tools.png)

- The tab opens on **Home**: your pinned and recent tools, and a card per category with how many tools it has and the first ones; a card opens that category. The last tool you used waits on the **Tool** tab.
- The list on the left has every tool. Type in the search box to filter by name, category or keyword (`jwt`, `base64`, `cert`, `yaml`…). Pinned tools (the star) come first.
- Each tool shows an **input**, its **options** and the **output**. Input and output are code editors: JSON and XML are highlighted (picked from the text), with line numbers and find (Ctrl+F). Most tools run as you type. Slow or networked ones (TLS inspector, key generation, password hashing, PBKDF2) have a **Run** button instead.
- Structured results (a certificate's subject and dates, a JWT's claims, every hash at once) show as a table above the output. Click a value to select and copy it.
- **Use as input** runs the tool again on its output, for example to decode twice. **Copy** copies the output.
- **Recent inputs** (the history button) lists what you last left in a tool. Inputs of Crypto and Security tools are never kept, because they are keys, passwords and tokens.

Every tool is also in the command palette (Ctrl+Shift+P, type `Developer tools`).

![The JWT decode / verify tool: a pasted token, its algorithm and dates, and the decoded JSON](../images/user-guide/developer-tools-jwt.png)

## The Tools pane

The sidebar has a **Tools** tab next to Collections and Source Control (the wrench icon; **View > Panels > Developer tools** shows it too). It lists every tool under its category, with the number of tools beside each one.

- **Pinned** (the tools you starred in the Developer tools tab) and **Recent** (the last six you used) come first, above the categories, when you aren't searching.
- Click a category to collapse or expand it.
- Type in the search box to find a tool. The search is fuzzy: the letters only have to appear in order, so `b64` finds *Base64* and `jdv` finds *JWT decode / verify*. Keywords and category names match too. The best matches come first. Esc clears the search, and Down moves into the list.
- Click a tool, or press Enter on it, to open it in the Developer tools tab. If the tab is already open, it switches to that tool.

## Smart input

Paste anything and PostFree recognizes what it is: a JWT, Base64, a Unix timestamp, a PEM certificate or key, an `otpauth://` URI, a data URI, gzip data, a URL, JSON, YAML or XML. The matching tools are offered above the options ("Looks like input for…").

In any code editor (request bodies, responses, scripts), right-click and choose **Open in Developer tools**. The selection, or the whole text, opens on the tool that recognizes it. The menu names that tool, for example *Open in Developer tools: JWT decode / verify*.

## Recipes

A recipe chains tools: each step's output is the next step's input, recomputed as you type. For example, *Base64* (decode) → *Decompress* → *Format JSON* turns a compressed, encoded payload into readable JSON.

- **Add to recipe** on a tool adds it, with its current options, as the next step. **Add step…** in the Recipe tab picks any tool that can be chained.
- Each step shows its output, its time, and its error if it failed. A failed step stops the steps after it.
- **Save…** keeps the recipe in the app settings; saved recipes are listed under the tools.

## The tools

| Category | Tools |
|---|---|
| Encode | Base64 and Base64URL, URL encode/decode, HTML entities, hex, Unicode escapes |
| Crypto | Hashes (MD5, SHA-1, SHA-2, SHA-3), HMAC, encrypt/decrypt (AES-GCM, AES-CBC/CTR/ECB, ChaCha20-Poly1305, CryptoJS/OpenSSL passphrase), RSA encrypt/decrypt, RSA and ECDSA sign/verify, key pair generator, JWT decode/verify and sign, PBKDF2 |
| Security | Certificate inspector (PEM, DER, PKCS#12, chains), TLS inspector for a live host, self-signed certificate and CSR generators, CSR decoder, key converter (PEM ↔ JWK/JWKS ↔ DER, PKCS#12 bundles), TOTP/HOTP codes, OAuth PKCE pair, password hashing and verification (bcrypt, scrypt, Argon2id, PBKDF2) |
| Data | Format/minify/sort JSON, JSON ↔ YAML, XML, CSV and query strings, JSONPath, JSON Schema infer/validate, types from JSON (TypeScript, C#, Go, Python, Java, Kotlin, Rust, JSON Schema), JSON diff, timestamp converter |
| Text | Regex tester (groups, replace), text diff, case conversion, sort/dedupe/trim lines, statistics, escaping for C#, Java, JavaScript, SQL, shells, CSV, regex and XML |
| Bytes | Compress/decompress (gzip, deflate, zlib, brotli), hex viewer, number bases, Unicode inspector and invisible-character stripping, data URIs, file type from magic bytes, raw protobuf, MessagePack and CBOR decoders |
| Web | URL parser and builder (IDN, normalize, edit query), query string ↔ JSON and form encoding, Set-Cookie and Cookie parser and builder (prefix and SameSite rules), User-Agent parser, raw HTTP headers explained (Cache-Control, Authorization, CSP, HSTS, CORS, Link and missing security headers) |
| Network | DNS lookup and reverse lookup (optional DNS-over-HTTPS for every record type, off by default because it sends the name to Cloudflare), TCP port check for lists and ranges, ping, IPv4/IPv6 CIDR calculator |
| Reference | HTTP status codes, HTTP headers, MIME types, and a CORS explainer (simple request or preflight, and the headers the server must send) |
| Generate | UUID v4/v7, ULID, NanoID, passwords and random secrets, cron explainer with the next runs, lorem ipsum, fake data from any `{{$random…}}` generator |

`{{$totp secret}}` is also a [dynamic variable](dynamic-variables.md): it sends the current code for a base32 secret or an `otpauth://` URI.

## From scripts

`pf.tools` runs the offline tools from pre-request and post-response scripts, for example `pf.tools.totp(secret)` or `pf.tools.run('data-json-yaml', text)`. See [Scripts](scripts.md#pftools).
