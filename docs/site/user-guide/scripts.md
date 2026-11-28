# Scripts

Scripts are JavaScript that runs before a request is sent (pre-request) and after its response arrives (post-response, also called tests). They use a Postman-compatible `pm` object: read and set variables, change the outgoing request, assert on the response, and steer a collection run. The full API is in the [pm API reference](pm-api.md).

Scripts run for HTTP and GraphQL requests, both when you send a single request and in the [collection runner](collection-runner.md) and [monitors](monitors.md). WebSocket and gRPC requests don't run scripts.

## Where scripts live

| Item | Where to edit |
| --- | --- |
| Request | The request tab's **Scripts** tab. A dot on the tab means the request has scripts. |
| Folder | The folder tab's **Scripts** tab. |
| Collection | The collection tab's **Scripts** tab (a collection is the top-level folder). |

Each item has two stages, **Pre-request** and **Post-response**. A stage holds an ordered list of steps; each step has an optional name, its code and an **Enabled** check box. Scripts are saved in the item's file with the rest of the request or folder, so they are shared through git. See [Workspace files](../workspace-format/files.md).

## Execution order

For one send:

1. Pre-request steps of the collection, then of each folder from the outermost to the innermost, then of the request.
2. The request is sent.
3. Post-response steps in the same order: collection, folders, request.

Within an item, steps run top to bottom and disabled steps are skipped. Inherited and own steps share the same request and the same variables.

The Scripts tab shows this pipeline on the left: inherited steps (with a lock icon and a link to the folder or collection that owns them), the item's own pre-request steps, a **Send** marker, then inherited and own post-response steps. Inherited steps are read-only here; click the owner link to open the folder or collection and edit them.

### Errors

- A failing pre-request step stops the run: later steps don't run and the request is not sent.
- A failing post-response step stops the remaining post-response steps.
- Tests, console lines and variable changes made before the error are kept.

The error shows above the response tabs and names the item, for example:

```text
Pre-request script of 'Get user': token is not defined
Post-response step 'Check schema' of 'Users': expected 'a' to equal 'b'
```

The short form is used when a stage is a single unnamed step. With several steps, the step name (or `Step n` for an unnamed step) appears in the error.

## Editing steps

| Action | Button | Key (in the step list) |
| --- | --- | --- |
| Add a step after the selected one | **+** next to the stage title | Insert |
| Delete the selected step | Delete step | Del |
| Rename | The name box above the editor | F2 |
| Enable or disable | The check box on the row or **Enabled** | Space |
| Move | Move up / Move down, or drag a row | Alt+Up / Alt+Down |

The step name is shown in console lines and errors. An unnamed step is labelled `Step 1`, `Step 2`, and so on by position.

> [!NOTE]
> A stage with a single enabled, unnamed step is saved as a plain script, the same shape as an imported Postman script. Anything else is saved as a step list.

## The script editor

The editor highlights JavaScript and offers completion for the scripting API.

Completion opens:

- after `.` (members of `pm`, `pm.response`, `console`, assertion chains and so on);
- after `("` or `('` as the first argument of variable and header methods, such as `pm.environment.get("`, listing the variable names of that scope or the last response's header names;
- after `{{` inside a string, listing variable names and dynamic variables; the infrastructure inventory's `infra.*` values are a submenu: one `infra.` entry, then one per item, then its fields (accepting a level opens the next);
- on Ctrl+Space, at once.

When opened by typing, completion waits for Preferences > General > **Autocomplete delay (ms)**. Tab or Enter accepts, Esc closes. Nothing is suggested inside comments or unrelated strings.

What completion knows:

- The `pm` surface, with each member's signature and a short description. Members that only make sense after the response (`pm.response`, `pm.test`, `pm.expect`) are offered in post-response scripts only.
- The [libraries](#libraries): `CryptoJS` (encoders, hashes, AES and what they return), `_` and `pm.crypto`.
- Variable names of each scope (environment, collection, globals, local, iteration data), labelled with the scope they resolve from.
- In post-response scripts, the header names and the JSON body paths of the tab's last response: typing `pm.response.json().` lists the top-level properties, and the chain continues into nested objects and the first element of arrays. A one-line alias such as `const body = pm.response.json();` works too.
- Tool ids of the [developer tools](developer-tools.md) in `pm.tools.run("`, `result("` and `options("`.
- Snippets: **test status is 200**, **test body has property**, **save token to environment** (post-response only), **set header** and **sendRequest**.

Suggestions are ranked by prefix match first, then by fuzzy match; among equal matches, the ones you accepted recently in this session come first.

## Console output

`console.log`, `info`, `warn`, `error` and `debug` write to the response's **Console** tab and the [Console panel](console.md) (View > Panels > Console). When a stage has more than one step, each line is prefixed with the step name, for example `[Check schema] status ok`. See [Responses](responses.md#console).

## Variables set by scripts

Scripts read and write the same scopes as `{{variable}}` references (see [Variables](variables.md)):

| Scope | Lasts |
| --- | --- |
| `pm.environment` | Saved after the send as current values of the environment it ran with (the active one, or the one picked in **Send with environment**), local to your machine; secret variables stay secret. With no environment active they are kept for "No environment", so later requests without one see them. |
| `pm.collectionVariables`, `pm.globals` | Saved after the send, or the collection run, as local current values (of the collection, or of the globals): later requests read them. They are not written back to the collection or the workspace files, so they aren't shared or committed. |
| `pm.variables` (`set`) | The send, or the whole collection run. |
| `pm.iterationData` | The current iteration of a collection run. |

Pre-request changes to `pm.request` (URL and query params, method, headers, body, auth) are what gets sent. They apply to a copy of the request; the saved request is never changed.

## Changing the response

Post-response scripts can rewrite the response with `pm.response.setBody`, `pm.response.setStatus` and the `pm.response.headers` methods, for example to unwrap an API envelope or drop a noisy header. Later post-response steps see the changed response and it becomes the send's response; the response as received is kept as well. See [Changing the response](pm-api.md#changing-the-response).

`pm.visualizer.set(template, data)` renders an HTML view of the response from a Handlebars-style template. See [pm.visualizer](pm-api.md#pmvisualizer).

## The request as sent

Each send records what actually went out: the method, the final headers (including auth, cookies from the jar, `User-Agent` and the body's content headers) and the body. Text bodies (raw, JSON, GraphQL, URL-encoded forms) are kept up to 64 KB; a multipart body is recorded as a short description such as `multipart/form-data, 3 parts` and a file body as `file name.ext`. Answers to secret `{{$prompt}}` variables are masked, also inside a Basic `Authorization` header.

## Libraries

Scripts can use the libraries Postman scripts usually rely on. They are built in (nothing is downloaded) and load the first time a script uses them, so scripts that don't use them run as fast as before.

| Name | How to get it | What it is |
| --- | --- | --- |
| CryptoJS | the `CryptoJS` global, or `require('crypto-js')` | A crypto-js 4 subset, compatible with its output. |
| lodash | the `_` global, or `require('lodash')` | A lodash 4 subset. |
| moment | `require('moment')` | A moment subset for formatting and date math. |
| uuid | `require('uuid')` | `v4()`, `v7()`, `validate(s)`, `version(s)`; `uuid()` is `v4()`. |
| atob, btoa | the globals, or `require('atob')` and `require('btoa')` | Base64 for Latin-1 strings. |

Your own modules load from the workspace's [script library](script-library.md): `require('scripts/auth/login')`. Any other name fails with an error that lists these. The cryptography itself runs in the app's .NET code, so hashing and encrypting large values is fast.

### CryptoJS

The usual Postman signing snippets work unchanged:

```javascript
// HMAC-SHA256 signature in Base64
const signature = CryptoJS.HmacSHA256(message, secret).toString(CryptoJS.enc.Base64);

// MD5 in hex
const hash = CryptoJS.MD5(pm.request.body.raw).toString();

// Passphrase encryption (OpenSSL format, "U2FsdGVkX1..."), compatible with CryptoJS and openssl enc -aes-256-cbc -md md5
const encrypted = CryptoJS.AES.encrypt("secret text", "passphrase").toString();
const text = CryptoJS.AES.decrypt(encrypted, "passphrase").toString(CryptoJS.enc.Utf8);

// AES with a key and IV
const key = CryptoJS.enc.Hex.parse("000102030405060708090a0b0c0d0e0f");
const iv = CryptoJS.enc.Hex.parse("0f0e0d0c0b0a09080706050403020100");
const ciphertext = CryptoJS.AES.encrypt("text", key, { iv, mode: CryptoJS.mode.CBC, padding: CryptoJS.pad.Pkcs7 }).toString();
```

| Part | Supported |
| --- | --- |
| `lib.WordArray` | `words`, `sigBytes`, `toString(encoder)`, `concat`, `clamp`, `clone`; `WordArray.create(words, sigBytes)` or `create(Uint8Array)`, `WordArray.random(n)` |
| `enc` | `Hex`, `Base64`, `Base64url`, `Utf8`, `Latin1`, `Utf16` (`Utf16BE`), `Utf16LE`, each with `parse` and `stringify` |
| Hashes | `MD5`, `SHA1`, `SHA256`, `SHA384`, `SHA512`, returning a WordArray |
| HMAC | `HmacMD5`, `HmacSHA1`, `HmacSHA256`, `HmacSHA384`, `HmacSHA512` (message first, then key) |
| `PBKDF2(password, salt, { keySize, iterations, hasher })` | `keySize` in 32-bit words (default 4); defaults follow crypto-js 4.2: 250000 iterations, `CryptoJS.algo.SHA256` |
| `AES.encrypt` / `AES.decrypt` | A string key is a passphrase (key and IV derived as OpenSSL does; the result has `ciphertext`, `key`, `iv` and `salt`). A WordArray key takes `iv`, `mode` (`CryptoJS.mode.CBC`, `ECB`, `CTR`) and `padding` (`CryptoJS.pad.Pkcs7`, `NoPadding`). `decrypt` returns a WordArray: call `.toString(CryptoJS.enc.Utf8)` for text. |

As in CryptoJS, a string passed where bytes are expected is read as UTF-8 text. Not included: SHA-224, CryptoJS's SHA3 (an early Keccak that differs from standard SHA-3; use `pm.crypto.hash('sha3-256', ...)`), RIPEMD-160, progressive hashing (`CryptoJS.algo.SHA256.create()`), DES, Triple DES, Rabbit, RC4 and the CFB and OFB modes.

### lodash

`_` offers `get`, `set`, `has`, `unset`, `pick`, `omit`, `map`, `filter`, `reject`, `find`, `findIndex`, `some`, `every`, `each` / `forEach`, `reduce`, `includes`, `keys`, `values`, `mapValues`, `assign`, `merge`, `sortBy`, `orderBy`, `groupBy`, `keyBy`, `countBy`, `uniq`, `uniqBy`, `flatten`, `flattenDeep`, `chunk`, `compact`, `head` / `first`, `last`, `sum`, `sumBy`, `min`, `max`, `isEmpty`, `isEqual`, `isMatch`, `clone`, `cloneDeep`, the `is*` type checks, `random`, `sample`, `shuffle`, `range`, `times`, `words`, `capitalize`, `upperFirst`, `camelCase`, `kebabCase`, `snakeCase`, `startCase`, `trim`, `padStart` and `padEnd`. Iteratees accept lodash's shorthands: a property name (`_.map(users, 'name')`), an object to match (`_.filter(users, { active: true })`) or a `[path, value]` pair. Chaining (`_(x).map(...).value()`, `_.chain`), `debounce` and `throttle` are not included.

### moment

```javascript
const moment = require('moment');
pm.environment.set('today', moment().format('YYYY-MM-DD'));
pm.environment.set('expires', moment.utc().add(1, 'hour').toISOString());
```

Supported: `moment()`, `moment(value)` for milliseconds, a `Date`, an ISO 8601 string or another moment, `moment.utc(...)`, `moment.unix(seconds)`; `format` with the tokens `YYYY YY MMMM MMM MM M Do DD D dddd ddd dd d HH H hh h mm m ss s SSS SS S A a Z ZZ X x Q` and `[literal text]`; `add` and `subtract` (years to milliseconds, or an object such as `{ days: 1 }`), `startOf` / `endOf`, `diff(other, unit, float)`, `isBefore`, `isAfter`, `isSame`, `utc()`, `local()`, `toISOString`, `toDate`, `unix`, `valueOf`, `clone`, `isValid` and the getters and setters (`year()`, `month()`, `date()`, `hour()`, ...). Not included: parsing with a format (`moment(text, 'DD/MM/YYYY')` reads `text` as ISO 8601), locales, durations, time zones other than UTC and this computer's, and relative time such as `fromNow()`.

### pm.crypto

`pm.crypto` is a PostFree addition (not in Postman) for what CryptoJS can't do, such as AES-GCM, RSA, ECDSA and JWTs.

- **Binary inputs** (keys, data, IVs) are a string, read as UTF-8 text, or `{ hex: '...' }`, `{ base64: '...' }`, `{ base64url: '...' }`, a CryptoJS WordArray or a `Uint8Array`.
- **Outputs** are strings in the encoding you name: `'hex'`, `'base64'`, `'base64url'` or `'utf8'`. Hashes default to `'hex'`, ciphertexts and signatures to `'base64'`.
- **Decrypt and verify** read their input in the same encoding the matching encrypt or sign wrote (option `enc`), so the defaults round-trip. Decrypted text is returned as UTF-8 (option `output` for another encoding).
- **Hash names** are `'md5'`, `'sha1'`, `'sha256'`, `'sha384'`, `'sha512'`, `'sha3-256'`, `'sha3-384'`, `'sha3-512'` (SHA-3 needs Windows 11 or a recent OpenSSL).

| Member | Description |
| --- | --- |
| `hash(alg, data, enc = 'hex')` | Digest of `data`. |
| `hmac(alg, key, data, enc = 'hex')` | HMAC of `data` with `key`. |
| `randomBytes(n, enc = 'hex')` | `n` cryptographically random bytes. |
| `uuid(version = 4)` | A random UUID, or a time-ordered one with `7`. |
| `aesGcmEncrypt(key, plaintext, { iv, aad, enc })` | AES-GCM with a 16, 24 or 32-byte key. Returns nonce (12 bytes), ciphertext and tag (16 bytes) together; without `iv` a random nonce is used. |
| `aesGcmDecrypt(key, data, { aad, enc, output })` | Opens `aesGcmEncrypt`'s output; fails if the data or the AAD was changed. |
| `rsaEncrypt(publicPem, data, { padding, enc })` | `padding`: `'oaep-sha256'` (default), `'oaep-sha1'` or `'pkcs1'`. |
| `rsaDecrypt(privatePem, data, { padding, enc, output })` | Decrypts with the private key. |
| `rsaSign(privatePem, data, { hash = 'sha256', pss = false, enc })` | PKCS#1 v1.5 signature, or PSS with `pss: true`. |
| `rsaVerify(pem, data, signature, { hash, pss, enc })` | `true` when the signature is valid. |
| `ecSign(privatePem, data, { hash, enc })` | ECDSA (P-256, P-384, P-521) with the signature as r and s concatenated, as JWTs and WebCrypto use. The hash defaults to the curve's (SHA-256 for P-256). |
| `ecVerify(pem, data, signature, { hash, enc })` | `true` when the signature is valid. |
| `jwt.sign(payload, keyOrSecret, { alg = 'HS256', header })` | A signed JWT. `alg`: `HS256/384/512` with a secret, `RS*`, `PS*` or `ES*` with a PEM private key, or `none`. `header` adds fields (such as `kid`). |
| `jwt.decode(token)` | `{ header, payload, signature }`, without verifying. |
| `jwt.verify(token, keyOrSecret)` | `true` when the signature checks out with the secret or PEM public key; `false` otherwise and for unsigned (`none`) tokens. |

PEM keys can be PKCS#8 (`BEGIN PRIVATE KEY`), PKCS#1 (`BEGIN RSA PRIVATE KEY`), SEC1 (`BEGIN EC PRIVATE KEY`) or public (`BEGIN PUBLIC KEY`); a certificate (`BEGIN CERTIFICATE`) works where a public key is expected. Keep keys and secrets in secret environment variables rather than in the script.

```javascript
// Sign a short-lived JWT for the request
const now = Math.floor(Date.now() / 1000);
const token = pm.crypto.jwt.sign({ sub: 'tester', iat: now, exp: now + 300 }, pm.environment.get('jwtSecret'));
pm.request.headers.upsert({ key: 'Authorization', value: 'Bearer ' + token });

// Encrypt a field with AES-GCM and a Base64 key
const sealed = pm.crypto.aesGcmEncrypt({ base64: pm.environment.get('aesKey') }, JSON.stringify({ card: '4111' }));
```

## Sandbox and limits

Each step runs in its own fresh JavaScript engine. A variable or function declared in one step is not visible in the next; pass values between steps through `pm.variables` or another scope. Scripts have no access to .NET, the file system or npm packages (`require` loads only the [bundled libraries](#libraries) and the workspace's [script library](script-library.md)); the only way out is `pm.sendRequest`. A script can't read files, but it can name a file to upload (a form-data file part or a file body). Only files in the workspace folder are allowed, and never its `.postfree` or `.git` folders. See [Files from scripts](pm-api.md#files-from-scripts).

Limits are set in Preferences > Scripting > Sandbox:

| Setting | Default | Range | Effect |
| --- | --- | --- | --- |
| Script timeout (ms) | 10000 | 100 to 600000 | A script running longer is stopped with "Script timed out after 10s." |
| Memory limit (MB) | 256 | 16 to 4096 | A script allocating more is stopped. |
| Recursion limit | 256 | 16 to 10000 | Deepest call stack a script may build. |
| Allow pm.sendRequest | On | | Off: `pm.sendRequest` throws "pm.sendRequest is disabled in Preferences → Scripting." |
| Allow files outside the workspace | Off | | On: scripts may upload files from anywhere on this computer. `.postfree`, `.git` and the app data folder stay off limits. |
| Scripts update initial values | Off | | On: `pm.environment.set` also writes the shared initial value of a non-secret variable (adding the variable when the environment lacks it). `unset` and `clear` still change only current values. |
| Strict mode | Off | | Runs scripts as `"use strict"` JavaScript (undeclared variables are errors). |

The timeout applies to each step separately, and time spent waiting for `pm.sendRequest` counts toward it. Cancelling the request also stops a running script.

Scripts run off the UI thread, so a slow script doesn't freeze the app.

### pm.tools

`pm.tools` runs the offline [developer tools](developer-tools.md) from a script, with the same code as the Developer tools tab:

```javascript
// Two-factor code for a login step
pm.environment.set('otp', pm.tools.totp(pm.environment.get('totpSecret')));

// Any tool by id, with its options by key; pm.tools.list() names them
const yaml = pm.tools.run('data-json-yaml', pm.response.text());
const parts = pm.tools.result('web-url', pm.request.url.toString()).fields;

// Shortcuts
pm.tools.base64('text');            // encode; pm.tools.base64(b64, true) decodes
pm.tools.gunzip(pm.response.text()); // gzip, zlib, deflate or brotli in Base64, to text
pm.tools.timestamp('1730203200');    // { 'Unix seconds': ..., 'ISO 8601 (UTC)': ..., ... }
pm.tools.hex('hi'); pm.tools.url('a b'); pm.tools.html('<b>');   // encode; a second argument true decodes
pm.tools.formatJson(body);           // also minifyJson, jsonToYaml, jsonToXml, jsonToCsv: a string or a value
pm.tools.jsonPath(body, '$.items[*].id'); // the matches, parsed
pm.tools.yamlToJson(text);           // also csvToJson, xmlToJson: parsed values
pm.tools.case('user id', 'snake_case'); // 'user_id'

// Finding tools and their options
pm.tools.find('yaml');               // [{ id, name, category, description }, ...]
pm.tools.options('enc-url');         // [{ key: 'mode', kind: 'choice', choices: [...], default }]
```

`run` throws `Error('<id>: <message>')` for input a tool can't handle; `result` returns `{ output, fields, error }` instead. Only the offline tools are available: network tools, key generation and password hashing are left out, so a script (or a monitor on the server) can't probe networks or stall on a slow hash.

