# pm API reference

This page lists everything a PostFree script can use. The API follows Postman's `pm` object, but only the members below exist. Where PostFree differs from Postman, the table says so. For where scripts run and in what order, see [Scripts](scripts.md).

## Globals

| Name | Description |
| --- | --- |
| `pm` | The scripting API (below). |
| `postman` | Legacy object with one method, `postman.setNextRequest(name)`. |
| `console` | Writes to the response's Console tab. |
| `btoa(text)` | Base64-encodes a Latin-1 string. |
| `atob(base64)` | Decodes Base64 to a Latin-1 string. |
| `CryptoJS` | A crypto-js subset: hashes, HMAC, PBKDF2, AES and encoders. See [Libraries](scripts.md#libraries). |
| `_` | A lodash subset. See [Libraries](scripts.md#libraries). |
| `require(name)` | Loads a bundled library: `crypto-js`, `lodash`, `moment`, `uuid`, `atob` or `btoa`. See [Libraries](scripts.md#libraries). |

Standard JavaScript built-ins (`JSON`, `Math`, `Date`, `RegExp`, array and string methods, classes, arrow functions) are available. Scripts have no access to npm packages, .NET or the file system.

## pm

| Member | Stage | Description |
| --- | --- | --- |
| `pm.variables` | both | All scopes, narrowest wins. `set` writes the local scope. |
| `pm.environment` | both | The active environment. |
| `pm.collectionVariables` | both | Variables of the request's collection. |
| `pm.globals` | both | Workspace-wide global variables. |
| `pm.iterationData` | both | The current data row of a collection run. |
| `pm.request` | both | The request being sent. Changes made in pre-request scripts are sent. |
| `pm.response` | post-response | The response. `undefined` in pre-request scripts. Post-response scripts can change it. |
| `pm.test(name, fn)` | both | Records a named test. |
| `pm.expect(value)` | both | Starts an assertion chain. |
| `pm.sendRequest(request, callback?)` | both | Sends another HTTP request. Without a callback, returns a promise. |
| `pm.sql.query(connection, sql, params?)` | both | Runs one read-only SQL statement on a workspace database connection; returns the rows. |
| `pm.visualizer` | post-response | Renders an HTML view of the response from a template. |
| `pm.execution.setNextRequest(name)` | both | Picks the next request of a collection run. |
| `pm.crypto` | both | PostFree only (not in Postman): hashes, HMAC, AES-GCM, RSA, ECDSA, JWT and random values. See [pm.crypto](scripts.md#pmcrypto). |

Completion in the editor offers `pm.response`, `pm.test`, `pm.expect` and `pm.visualizer` in post-response scripts only, but all of them except `pm.response` work in either stage.

## Variable scopes

`pm.variables`, `pm.environment`, `pm.collectionVariables`, `pm.globals` and `pm.iterationData` share the same methods.

| Method | Returns | Description |
| --- | --- | --- |
| `get(name)` | string or `undefined` | The value, or `undefined` when it isn't set. |
| `has(name)` | boolean | Whether the variable is set. |
| `set(name, value)` | | Sets the variable. Strings are stored as is, `null` and `undefined` as an empty string, objects and arrays as JSON, other values as `String(value)`. |
| `unset(name)` | | Removes the variable from this scope. |
| `clear()` | | Removes every variable in this scope. |
| `toObject()` | object | All variables of the scope as a `name → value` object. |
| `replaceIn(text)` | string | Resolves `{{variables}}` and dynamic variables in `text`. |

Scope details:

| Scope | `get`, `has`, `toObject` | `set`, `unset`, `clear` |
| --- | --- | --- |
| `pm.variables` | Every scope, narrowest first: local, iteration data, environment, collection, globals. | The local scope, which lasts for the send or the collection run. |
| `pm.environment` | The active environment, with your local current values. | The environment. Saved as current values of the active environment after the send. |
| `pm.collectionVariables` | The collection's enabled variables. | For this send or collection run only; the collection file is not changed. |
| `pm.globals` | The workspace's enabled globals. | For this send or collection run only. |
| `pm.iterationData` | The current row of the data file. | The current iteration only. |

All values are strings. `replaceIn` always resolves against every scope, whichever scope object you call it on.

```javascript
const token = pm.environment.get("token");
pm.collectionVariables.set("lastId", 42);         // stored as "42"
pm.variables.set("payload", { a: 1 });            // stored as '{"a":1}'
const url = pm.variables.replaceIn("{{baseUrl}}/users/{{$randomInt 1 10}}");
```

## pm.request

| Member | Type | Description |
| --- | --- | --- |
| `url` | Url | The URL as entered, `{{variables}}` unresolved (see below). Assign a string to change it. |
| `method` | string | The HTTP method. Assign to change it; a changed method is upper-cased. |
| `headers` | HeaderList | The request headers, including disabled ones (see below). |
| `body` | RequestBody | The body (see below). |
| `auth` | RequestAuth | The auth this send uses, inherited from a folder or the collection included (see below). |

Everything is read from a copy of the request; only what a script changes is sent differently, and the saved request is never changed.

```javascript
pm.request.headers.upsert({ key: "X-Request-Id", value: pm.variables.replaceIn("{{$guid}}") });
pm.request.url.query.upsert({ key: "debug", value: "1" });
const body = JSON.parse(pm.request.body.raw);
body.sentAt = new Date().toISOString();
pm.request.body.raw = JSON.stringify(body);
```

### Url

`pm.request.url` is an object that reads as its text where a string is expected: `String(pm.request.url)`, `"" + pm.request.url`, template literals and `JSON.stringify` all give the URL. The common string methods (`includes`, `startsWith`, `endsWith`, `indexOf`, `replace`, `split`, `slice`, `match`, `toLowerCase` and so on) and `length` work on it too.

| Member | Description |
| --- | --- |
| `toString()` | The URL as text. |
| `update(url)` | Replaces the whole URL. Assigning a string to `pm.request.url` does the same. |
| `query` | The query params as a [list](#property-lists). Changing it rewrites the URL. |
| `getQueryString()` | The enabled params as text, without the `?`. |

The URL text is kept exactly as typed until a script changes the query. A rewritten query keeps `{{variables}}` as they are and escapes only spaces, `&` and `#` (and `=` in names), so values you add are not URL-encoded twice. A param without `=` (such as `?flag`) has the value `null`. Disabled params are not in the list and stay as they are.

```javascript
const q = pm.request.url.query;
q.upsert({ key: "page", value: 2 });
q.remove("debug");
q.add({ key: "since", value: "{{lastRun}}" });
console.log(pm.request.url.getQueryString()); // page=2&since={{lastRun}}
```

### RequestBody

| Member | Description |
| --- | --- |
| `mode` | `none`, `raw`, `json`, `urlencoded`, `formdata`, `file` or `graphql`. Assign one of these to change the mode (`formurlencoded` and `binary` are read too). |
| `raw` | The raw body text (for GraphQL, the query), or `null`. Assign to change it; an object is stored as its JSON text. Setting it while the mode is `none` switches the mode to `raw`. |
| `urlencoded`, `formdata` | The form fields as a [list](#property-lists) of `{ key, value, type }` items; a file part also has `src`, its path. Both names give the same list (a request has one set of form fields). Assigning a list switches the mode. |
| `file` | The file body as `{ src }`, or `undefined`. Assigning `{ src }` (or a path string) switches the mode to `file`. |
| `graphql` | `{ query, variables }`. `variables` is the JSON text; an object assigned to it is sent as JSON. Assigning `{ query, variables }` switches the mode to `graphql`. |
| `update(body)` | Changes the body: a string replaces the raw text (a JSON body stays JSON, anything else becomes `raw`), an object such as `{ mode: "urlencoded", urlencoded: [...] }` sets the parts it names. |
| `toString()` | The raw text. |

A script can add file parts (`{ key, type: "file", src }`), point an existing one at another file by changing its `src`, and set a file body. The path follows the [file rules](#files-from-scripts). File parts the request already has are kept as they are unless the script changes their `src`. A script can also remove or reorder them.

```javascript
pm.request.body.update({ mode: "urlencoded", urlencoded: [{ key: "grant_type", value: "client_credentials" }] });
pm.request.body.formdata.upsert({ key: "note", value: "sent at " + Date.now() });
pm.request.body.formdata.add({ key: "avatar", type: "file", src: "fixtures/avatar.png" });
pm.request.body.formdata.each(p => { if (p.key === "doc") p.src = "fixtures/{{docName}}.pdf"; });
pm.request.body.file = { src: "fixtures/payload.bin" }; // or body.update({ mode: "file", file: { src } })
pm.request.body.graphql = { query: "query { me { id } }", variables: { id: 1 } };
```

### Files from scripts

Postman calls this the working directory. A path set by a script (`src` of a file part or file body, in `pm.request` or `pm.sendRequest`) follows these rules:

- A relative path resolves against the workspace folder (the one holding `workspace.json`). `{{variables}}` in it are resolved first.
- An absolute path must be inside the workspace folder. To allow other files on this computer, turn on **Allow files outside the workspace** in Preferences > Scripting (off by default).
- Even with that setting on, scripts can never read the workspace's `.postfree` folder (secrets, cookies, local state), any `.git` folder, or the app's data folder.
- Symbolic links and junctions are followed before these checks, and the real file is sent. A link inside the workspace can't reach anything the rules forbid.
- On Windows, 8.3 short names (`POSTFR~1`), alternate data streams (`name:stream`) and `\\?\` device paths are refused. Use the plain long path.
- Monitors run on the server, so scripts there can't use files at all.

A refused path fails the script with a message such as `pm.sendRequest: file '../notes.txt' is outside the workspace; allow it in Preferences → Scripting`. The file is read when the request is sent, streamed as for a file you pick yourself. The script never sees its contents.

These rules cover only paths set by scripts. Files you choose in the request editor are sent as they are, except when their path uses a variable a script set: `{{upload}}` in a file part, with a script calling `pm.variables.set('upload', …)`, is checked by the same rules. That includes an environment value a script saved in an earlier run; it counts as yours again once you change it in the environment editor. Network shares (`\\server\share`) are refused for script paths even with **Allow files outside the workspace** on.

### RequestAuth

| Member | Description |
| --- | --- |
| `type` | `noauth`, `basic`, `bearer`, `apikey`, `digest`, `ntlm` or `oauth2`. Assign to change it; `noauth` sends no auth. |
| `bearer`, `basic`, `apikey`, ... | The parameters of that type as a [list](#property-lists): `token` (bearer); `username`, `password` (basic, digest, ntlm, plus `domain`); `key`, `value`, `in` (`header` or `query`) for an API key. |
| `parameters()` | The current type's parameter list. |
| `update(params, type?)` | Sets parameters (an array of `{ key, value }` or a `name → value` object), switching to `type` when given. |
| `use(type, params)` | Switches to `type` with exactly these parameters. |
| `clear(type?)` | Removes the auth (when `type` is given, only if the auth has that type). |

An auth inherited from a folder or the collection reads like the request's own. It is copied onto the request only when a script changes it.

```javascript
pm.request.auth.update({ token: pm.environment.get("token") }, "bearer");
pm.request.auth.use("apikey", { key: "X-Api-Key", value: "{{apiKey}}", in: "header" });
if (pm.request.auth.type === "basic") console.log(pm.request.auth.basic.get("username"));
```

## HeaderList

`pm.request.headers` and `pm.response.headers` are header lists. Name lookups are case-insensitive and skip disabled headers.

| Method | Returns | Description |
| --- | --- | --- |
| `get(name)` | string or `undefined` | Value of the first enabled header with this name. |
| `has(name)` | boolean | Whether an enabled header with this name exists. |
| `all()` | `{ key, value, enabled }[]` | Enabled headers. |
| `each(fn)` | | Calls `fn(header)` for every enabled header. |
| `count()` | number | Number of enabled headers. |
| `toObject()` | object | Enabled headers as `name → value`; a repeated name keeps the last value. |
| `add(header)` | | Appends a header, keeping existing ones with this name. |
| `upsert(header)` | | Sets the value of the first enabled header with this name, or appends one. |
| `remove(name)` | | Removes every header with this name, enabled or not. A function `(header) => boolean` removes the headers it matches. |

`add` and `upsert` take `{ key, value }` (optionally `enabled: false` or `disabled: true`) or a `"Key: value"` string. Changing `pm.response.headers` changes the response (see [Changing the response](#changing-the-response)).

### Property lists

Query params, form fields and auth parameters are lists with the same methods, except that keys are case-sensitive. `add` and `upsert` take `{ key, value }` objects; for query params also a `"key=value"` string.

## pm.response

Available in post-response scripts.

| Member | Type | Description |
| --- | --- | --- |
| `code` | number | Status code, for example `200`. |
| `status` | string | Reason phrase, for example `"OK"`. |
| `responseTime` | number | Total time in milliseconds. |
| `responseSize` | number | Body size in bytes. |
| `headers` | HeaderList | Response headers. |
| `text()` | string | The body as text. |
| `json()` | any | The body parsed as JSON; throws if it isn't JSON. |
| `setBody(body)` | | Replaces the body. An object is stored as its JSON text. PostFree only, not in Postman. |
| `setStatus(code, reason?)` | | Replaces the status code and reason phrase (by default the standard phrase, such as `Not Found` for 404). PostFree only. |
| `to.have.status(code)` | | Throws unless the status matches. A number is compared with `code`, a string with the reason phrase. |
| `to.have.header(name)` | | Throws unless the response has this header. |
| `to.be.ok` | | Throws unless the status is 2xx (a property, not a call). |

```javascript
pm.test("Created", () => {
    pm.response.to.have.status(201);
    pm.response.to.have.header("Location");
});
```

### Changing the response

`setBody`, `setStatus` and the HeaderList methods on `pm.response.headers` change the response. `code`, `status`, `text()`, `json()` and the assertions see the change at once, later post-response steps see the changed response, and it becomes the send's response. The response as received is kept next to it. A script that changes nothing costs nothing extra.

The new body is stored as UTF-8 text, its content type comes from the `Content-Type` header, and a `Content-Length` header is updated to the new size. Changing only headers or the status keeps the received body bytes. Timing, size and the request as sent are those of the real response.

```javascript
// Unwrap an API envelope so later steps and the viewer see the payload.
const { data } = pm.response.json();
pm.response.setBody(data);
pm.response.headers.upsert({ key: "Content-Type", value: "application/json" });
pm.response.headers.remove("Set-Cookie");
```

## pm.test

`pm.test(name, fn)` runs `fn` at once. The test passes if `fn` returns without throwing and fails with the thrown error's message otherwise. Results appear in the response's Tests tab and in the collection runner. A failed test doesn't stop the script.

## pm.expect

`pm.expect(value)` starts a Chai-style chain. A failed assertion throws an `AssertionError` with a message like `expected 404 to equal 200`, which fails the surrounding `pm.test`.

### Chain words

These words return the same assertion and only make the chain readable:

`to`, `be`, `been`, `is`, `that`, `which`, `and`, `has`, `have`, `with`, `at`, `of`, `same`, `does`

`not` negates every assertion after it in the chain. `deep` makes a following `equal` compare deeply, like `eql`: `pm.expect({a: 1}).to.deep.equal({a: 1})` passes.

### Assertions

| Assertion | Aliases | Passes when |
| --- | --- | --- |
| `equal(v)` | `equals`, `eq` | `value === v` (after `deep`: as `eql`) |
| `eql(v)` | `eqls` | Deep equality of objects and arrays (same keys, equal values; `NaN` equals `NaN`). |
| `true` | | `value === true` |
| `false` | | `value === false` |
| `null` | | `value === null` |
| `undefined` | | `value === undefined` |
| `ok` | | `value` is truthy. |
| `exist` | | `value` is neither `null` nor `undefined`. |
| `empty` | | An empty string or array, or an object without keys. |
| `above(n)` | `gt`, `greaterThan` | `value > n` |
| `below(n)` | `lt`, `lessThan` | `value < n` |
| `least(n)` | `gte` | `value >= n` |
| `most(n)` | `lte` | `value <= n` |
| `include(v)` | `includes`, `contain`, `contains` | String: contains the substring. Array: has an element deeply equal to `v`. Object: has every key of `v` with a deeply equal value. |
| `property(name)` | | `name in value` |
| `property(name, v)` | | `value[name]` is deeply equal to `v`. |
| `lengthOf(n)` | | `value.length` (or `value.size`) equals `n`. |
| `match(re)` | `matches` | `re.test(String(value))` |
| `a(type)` | `an` | The type name matches, case-insensitive: `string`, `number`, `boolean`, `object`, `array`, `null`, `regexp`, `undefined`, `function`. |

`true`, `false`, `null`, `undefined`, `ok`, `exist` and `empty` are properties, not calls. `property` continues the chain on the property's value (unless negated), so `pm.expect(body).to.have.property("user").that.has.property("id")` works.

Other Chai assertions (such as `keys`, `oneOf`, `within`, `members` or `instanceOf`) are not available.

```javascript
const body = pm.response.json();
pm.test("User", () => {
    pm.expect(body).to.be.an("object");
    pm.expect(body.id).to.be.a("number").and.above(0);
    pm.expect(body.tags).to.include("admin");
    pm.expect(body.email).to.match(/@example\.com$/);
    pm.expect(body).to.not.have.property("password");
    pm.expect(body.roles).to.have.lengthOf(2);
    pm.expect(body.meta).to.eql({ version: 2 });
});
```

## pm.sendRequest

```javascript
pm.sendRequest(request, callback)
pm.sendRequest(request).then(res => ...)
```

Sends another HTTP request from a script.

`request` is a URL string or an object:

| Field | Description |
| --- | --- |
| `url` | Required. `{{variables}}` are resolved. |
| `method` | Default `GET` (`POST` for a GraphQL body). |
| `header` or `headers` | An array of `{ key, value }` objects or `"Key: value"` strings, a `name → value` object, or a HeaderList. |
| `body` | See below. |
| `auth` | Postman's shape: `{ type: "bearer", bearer: [{ key: "token", value: "..." }] }`. Types: `basic` (`username`, `password`), `bearer` (`token`), `apikey` (`key`, `value`, `in`), `noauth`; the parameters may also be a `name → value` object, or `pm.request.auth`. |
| `timeout` | Milliseconds for this call; it then fails with "pm.sendRequest timed out after N ms." Default: the request timeout in Preferences. |

`body` is one of:

| Body | Sent as |
| --- | --- |
| a string | Raw text (`text/plain`). |
| `{ mode: "raw", raw }` | Raw text; `raw` may be an object (sent as JSON). With `options: { raw: { language: "json" } }`, as `application/json`. |
| `{ mode: "urlencoded", urlencoded: [{ key, value }] }` | `application/x-www-form-urlencoded`. |
| `{ mode: "formdata", formdata: [{ key, value }] }` | `multipart/form-data`. A file part is `{ key, type: "file", src }`. |
| `{ mode: "file", file: { src } }` | The file as the body. |
| `{ mode: "graphql", graphql: { query, variables } }` | A GraphQL POST. |
| any other object | Its JSON text, as raw text. |

`callback(err, res)` receives `err` (an `Error`, with `res` null) when the send failed, otherwise `err` null and `res`, a response object with the same members as `pm.response`. Without a callback, `pm.sendRequest` returns a promise that resolves to `res` or rejects with `err`. Its `then` and `catch` callbacks run after the rest of the script, before the step ends, so tests and variables they set count.

```javascript
pm.sendRequest({
    url: "{{authUrl}}/token",
    method: "POST",
    auth: { type: "basic", basic: { username: "{{clientId}}", password: "{{clientSecret}}" } },
    body: { mode: "urlencoded", urlencoded: [{ key: "grant_type", value: "client_credentials" }] },
    timeout: 5000,
}).then(res => pm.environment.set("token", res.json().access_token))
  .catch(err => console.error(err.message));
```

```javascript
pm.sendRequest({
    url: "{{baseUrl}}/auth",
    method: "POST",
    header: { "Content-Type": "application/json" },
    body: JSON.stringify({ user: pm.environment.get("user") }),
}, (err, res) => {
    if (err) { console.error(err.message); return; }
    pm.environment.set("token", res.json().token);
});
```

Differences from Postman:

- The call is synchronous: the callback runs before `pm.sendRequest` returns (which then returns `undefined`), and a returned promise is already settled.
- Time spent waiting counts toward the script timeout.
- File paths follow the [file rules](#files-from-scripts). A refused file throws (it doesn't reach the callback), and nothing is sent.
- It can be turned off in Preferences > Scripting (**Allow pm.sendRequest**); calls then throw "pm.sendRequest is disabled in Preferences → Scripting."

## pm.sql.query

```javascript
const rows = pm.sql.query('orders', 'select id, status from orders where customer_id = $1', [42]);
```

| Argument | Meaning |
| --- | --- |
| `connection` | The name of a connection in the workspace's [Databases](databases.md) (case-insensitive). |
| `sql` | One statement. More than one is refused. |
| `params` | Optional array of values for `$1`, `$2`… (numbers, strings, booleans, null), on PostgreSQL and SQLite alike. |

It returns an array of objects, one per row, column name to value: at most 1,000 rows. Numbers and booleans stay typed, timestamps are ISO 8601 strings, and binary is Base64.

- The statement can only read, and the database enforces it. PostgreSQL runs it in a `READ ONLY` transaction that is rolled back; SQLite opens the file read-only with `PRAGMA query_only`. A write fails the script with the server's error ("cannot execute DELETE in a read-only transaction").
- The connection's `{{variables}}` resolve with the script's variables. Its password comes from this computer's local state.
- The call is synchronous. Time spent waiting counts toward the script timeout, and a query still running when the timeout passes is cancelled.
- An unknown connection name throws.

## pm.visualizer

```javascript
pm.visualizer.set(template, data)
pm.visualizer.clear()
```

`set` renders `template` with `data` into HTML, which is shown with the response. The last call wins, across all post-response steps of the send; `clear()` removes it. The template is rendered when `set` is called, so pass the values it needs in `data`.

Templates use a subset of Handlebars:

| Syntax | Output |
| --- | --- |
| `{{name}}`, `{{user.address.city}}` | The value, HTML-escaped. Missing values give nothing. |
| `{{{html}}}` or `{{&html}}` | The value as is, not escaped. |
| `{{#each list}}...{{/each}}` | The block once per array element or object property. Inside: `{{this}}` (the element), `{{this.name}}` or `{{name}}`, `{{@index}}`, `{{@key}}`, `{{@first}}`, `{{@last}}`, and `{{../name}}` for the enclosing context. Blocks nest. |
| `{{#if value}}...{{else}}...{{/if}}` | The first part when `value` is truthy (an empty array counts as false), else the `{{else}}` part. |
| `{{#unless value}}...{{/unless}}` | The opposite of `#if`. |
| `{{#with object}}...{{/with}}` | The block with `object` as the context. |
| `{{! comment }}` | Nothing. |
| `{{@root.name}}` | A value of the top-level data. |

Unlike Postman, helpers, partials and whitespace control (`{{~`) are not available, and the template runs no script of its own: there is no `pm.getData`. Other `{{#block}}` names and unbalanced blocks fail the script with an error.

```javascript
const users = pm.response.json().users;
pm.visualizer.set(`
  <table>
    <tr><th>#</th><th>Name</th><th>Admin</th></tr>
    {{#each users}}
      <tr><td>{{@index}}</td><td>{{name}}</td><td>{{#if admin}}yes{{else}}no{{/if}}</td></tr>
    {{else}}
      <tr><td colspan="3">No users</td></tr>
    {{/each}}
  </table>`, { users });
```

## pm.execution.setNextRequest

```javascript
pm.execution.setNextRequest("Login");   // run "Login" next
pm.execution.setNextRequest(null);      // end this iteration
postman.setNextRequest("Login");        // same, legacy form
```

In the [collection runner](collection-runner.md) and in [monitors](monitors.md), the run continues with the request whose name matches exactly (case-sensitive), wherever it is in the run order, including earlier requests. `null` or a name that doesn't exist ends the current iteration. If several calls happen during one request, the last one wins. When you send a single request, the call has no effect.

## console

| Method | Line written |
| --- | --- |
| `console.log(...values)` | The values, as is. |
| `console.info(...values)` | Prefixed with `[info]`. |
| `console.warn(...values)` | Prefixed with `[warn]`. |
| `console.error(...values)` | Prefixed with `[error]`. |
| `console.debug(...values)` | Prefixed with `[debug]`. |

Values are joined with spaces. Strings are written as is; objects, arrays, numbers and `null` as JSON; `undefined` as `undefined`; functions as `[Function]`; regular expressions as their source.
