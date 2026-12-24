# pf API reference

This page lists everything a PostFree script can use. Only the members below exist. Scripts written for Postman run too: `pm` is another name for `pf`, and Postman imports rename `pm.` to `pf.`. Where PostFree differs from Postman, the table says so. For where scripts run and in what order, see [Scripts](scripts.md).

## Globals

| Name | Description |
| --- | --- |
| `pf` | The scripting API (below). `pm` is the same object. |
| `postman` | Legacy object with one method, `postman.setNextRequest(name)`. |
| `console` | Writes to the response's Console tab. |
| `btoa(text)` | Base64-encodes a Latin-1 string. |
| `atob(base64)` | Decodes Base64 to a Latin-1 string. |
| `CryptoJS` | A crypto-js subset: hashes, HMAC, PBKDF2, AES and encoders. See [Libraries](scripts.md#libraries). |
| `_` | A lodash subset. See [Libraries](scripts.md#libraries). |
| `setTimeout(fn, ms, …args)`, `setInterval(fn, ms, …args)` | Call `fn` later, once or repeatedly. They run after the script's own code, and the script ends when none is left. |
| `clearTimeout(id)`, `clearInterval(id)` | Cancel them. |
| `require(name)` | Loads a bundled library: `crypto-js`, `lodash`, `moment`, `uuid`, `atob` or `btoa`. See [Libraries](scripts.md#libraries). |

Standard JavaScript built-ins (`JSON`, `Math`, `Date`, `RegExp`, array and string methods, classes, arrow functions) are available. Scripts have no access to npm packages, .NET or the file system.

`await` works at the top level of a script: `const res = await pf.sendRequest(url);`. Waiting counts toward the [script timeout](scripts.md#sandbox-and-limits).

## pf

| Member | Stage | Description |
| --- | --- | --- |
| `pf.variables` | both | All scopes, narrowest wins. `set` writes the local scope. |
| `pf.environment` | both | The active environment. |
| `pf.collectionVariables` | both | Variables of the request's collection. |
| `pf.globals` | both | Workspace-wide global variables. |
| `pf.iterationData` | both | The current data row of a collection run. |
| `pf.request` | both | The request being sent. Changes made in pre-request scripts are sent. |
| `pf.response` | post-response | The response. `undefined` in pre-request scripts. Post-response scripts can change it. |
| `pf.test(name, fn)` | both | Records a named test. |
| `pf.expect(value)` | both | Starts an assertion chain. |
| `pf.sendRequest(request, callback?)` | both | Sends another HTTP request. Without a callback, returns a promise. |
| `pf.cookies` | both | The cookies sent to the request's URL. |
| `pf.sleep(ms)` | both | PostFree only: waits. |
| `pf.sql.query(connection, sql, params?)` | both | Runs one read-only SQL statement on a workspace database connection; returns the rows. |
| `pf.visualizer` | post-response | Renders an HTML view of the response from a template. |
| `pf.execution.runRequest(nameOrId, callback?)` | both | Runs a saved request of the same collection, with its auth and scripts. |
| `pf.execution.setNextRequest(name)` | both | Picks the next request of a collection run. |
| `pf.execution.skipRequest()` | pre-request | Doesn't send the request. |
| `pf.info` | both | The request's name and id, the event and the collection run's iteration. |
| `pf.crypto` | both | PostFree only (not in Postman): hashes, HMAC, AES-GCM, RSA, ECDSA, JWT and random values. See [pf.crypto](scripts.md#pfcrypto). |

Completion in the editor offers `pf.response`, `pf.test`, `pf.expect` and `pf.visualizer` in post-response scripts only, but all of them except `pf.response` work in either stage.

## Variable scopes

`pf.variables`, `pf.environment`, `pf.collectionVariables`, `pf.globals` and `pf.iterationData` share the same methods.

| Method | Returns | Description |
| --- | --- | --- |
| `get(name)` | string or `undefined` | The value, or `undefined` when it isn't set. |
| `has(name)` | boolean | Whether the variable is set. |
| `set(name, value)` | | Sets the variable. Strings are stored as is, `null` and `undefined` as an empty string, objects and arrays as JSON, other values as `String(value)`. |
| `unset(name)` | | Removes the variable from this scope. |
| `clear()` | | Removes every variable in this scope. |
| `toObject()` | object | All variables of the scope as a `name → value` object. |
| `replaceIn(text)` | string | Resolves `{{variables}}` and dynamic variables in `text`. |

`pf.environment.name` is the active environment's name, `undefined` without one.

Scope details:

| Scope | `get`, `has`, `toObject` | `set`, `unset`, `clear` |
| --- | --- | --- |
| `pf.variables` | Every scope, narrowest first: local, iteration data, environment, collection, globals. | The local scope, which lasts for the send or the collection run. |
| `pf.environment` | The active environment, with your local current values. | The environment. Saved as current values of the active environment after the send. |
| `pf.collectionVariables` | The collection's enabled variables. | For this send or collection run only; the collection file is not changed. |
| `pf.globals` | The workspace's enabled globals. | For this send or collection run only. |
| `pf.iterationData` | The current row of the data file. | The current iteration only. |

All values are strings. `replaceIn` always resolves against every scope, whichever scope object you call it on.

```javascript
const token = pf.environment.get("token");
pf.collectionVariables.set("lastId", 42);         // stored as "42"
pf.variables.set("payload", { a: 1 });            // stored as '{"a":1}'
const url = pf.variables.replaceIn("{{baseUrl}}/users/{{$randomInt 1 10}}");
```

## pf.request

| Member | Type | Description |
| --- | --- | --- |
| `url` | Url | The URL as entered, `{{variables}}` unresolved (see below). Assign a string to change it. |
| `method` | string | The HTTP method. Assign to change it; a changed method is upper-cased. |
| `headers` | HeaderList | The request headers, including disabled ones (see below). |
| `body` | RequestBody | The body (see below). |
| `auth` | RequestAuth | The auth this send uses, inherited from a folder or the collection included (see below). |

Everything is read from a copy of the request; only what a script changes is sent differently, and the saved request is never changed.

```javascript
pf.request.headers.upsert({ key: "X-Request-Id", value: pf.variables.replaceIn("{{$guid}}") });
pf.request.url.query.upsert({ key: "debug", value: "1" });
const body = JSON.parse(pf.request.body.raw);
body.sentAt = new Date().toISOString();
pf.request.body.raw = JSON.stringify(body);
```

### Url

`pf.request.url` is an object that reads as its text where a string is expected: `String(pf.request.url)`, `"" + pf.request.url`, template literals and `JSON.stringify` all give the URL. The common string methods (`includes`, `startsWith`, `endsWith`, `indexOf`, `replace`, `split`, `slice`, `match`, `toLowerCase` and so on) and `length` work on it too.

| Member | Description |
| --- | --- |
| `toString()` | The URL as text. |
| `update(url)` | Replaces the whole URL. Assigning a string to `pf.request.url` does the same. |
| `query` | The query params as a [list](#property-lists). Changing it rewrites the URL. |
| `getQueryString()` | The enabled params as text, without the `?`. |

The URL text is kept exactly as typed until a script changes the query. A rewritten query keeps `{{variables}}` as they are and escapes only spaces, `&` and `#` (and `=` in names), so values you add are not URL-encoded twice. A param without `=` (such as `?flag`) has the value `null`. Disabled params are not in the list and stay as they are.

```javascript
const q = pf.request.url.query;
q.upsert({ key: "page", value: 2 });
q.remove("debug");
q.add({ key: "since", value: "{{lastRun}}" });
console.log(pf.request.url.getQueryString()); // page=2&since={{lastRun}}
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
pf.request.body.update({ mode: "urlencoded", urlencoded: [{ key: "grant_type", value: "client_credentials" }] });
pf.request.body.formdata.upsert({ key: "note", value: "sent at " + Date.now() });
pf.request.body.formdata.add({ key: "avatar", type: "file", src: "fixtures/avatar.png" });
pf.request.body.formdata.each(p => { if (p.key === "doc") p.src = "fixtures/{{docName}}.pdf"; });
pf.request.body.file = { src: "fixtures/payload.bin" }; // or body.update({ mode: "file", file: { src } })
pf.request.body.graphql = { query: "query { me { id } }", variables: { id: 1 } };
```

### Files from scripts

Postman calls this the working directory. A path set by a script (`src` of a file part or file body, in `pf.request` or `pf.sendRequest`) follows these rules:

- A relative path resolves against the workspace folder (the one holding `workspace.json`). `{{variables}}` in it are resolved first.
- An absolute path must be inside the workspace folder. To allow other files on this computer, turn on **Allow files outside the workspace** in Preferences > Scripting (off by default).
- Even with that setting on, scripts can never read the workspace's `.postfree` folder (secrets, cookies, local state), any `.git` folder, or the app's data folder.
- Symbolic links and junctions are followed before these checks, and the real file is sent. A link inside the workspace can't reach anything the rules forbid.
- On Windows, 8.3 short names (`POSTFR~1`), alternate data streams (`name:stream`) and `\\?\` device paths are refused. Use the plain long path.
- Monitors run on the server, so scripts there can't use files at all.

A refused path fails the script with a message such as `pf.sendRequest: file '../notes.txt' is outside the workspace; allow it in Preferences → Scripting`. The file is read when the request is sent, streamed as for a file you pick yourself. The script never sees its contents.

These rules cover only paths set by scripts. Files you choose in the request editor are sent as they are, except when their path uses a variable a script set: `{{upload}}` in a file part, with a script calling `pf.variables.set('upload', …)`, is checked by the same rules. That includes an environment value a script saved in an earlier run; it counts as yours again once you change it in the environment editor. Network shares (`\\server\share`) are refused for script paths even with **Allow files outside the workspace** on.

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
pf.request.auth.update({ token: pf.environment.get("token") }, "bearer");
pf.request.auth.use("apikey", { key: "X-Api-Key", value: "{{apiKey}}", in: "header" });
if (pf.request.auth.type === "basic") console.log(pf.request.auth.basic.get("username"));
```

## HeaderList

`pf.request.headers` and `pf.response.headers` are header lists. Name lookups are case-insensitive and skip disabled headers.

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

`add` and `upsert` take `{ key, value }` (optionally `enabled: false` or `disabled: true`) or a `"Key: value"` string. Changing `pf.response.headers` changes the response (see [Changing the response](#changing-the-response)).

### Property lists

Query params, form fields and auth parameters are lists with the same methods, except that keys are case-sensitive. `add` and `upsert` take `{ key, value }` objects; for query params also a `"key=value"` string.

## pf.response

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
| `to.have.header(name, value?)` | | Throws unless the response has this header (with exactly this value, when given). |
| `to.have.body(text?)` | | Throws unless the body is non-empty, equals `text`, or (a regular expression) matches it. |
| `to.have.jsonBody(path?, value?)` | | Throws unless the body is JSON; with a path such as `data.items[0].id`, unless that property exists (and deeply equals `value`, when given); with an object, unless the body deeply equals it. |
| `to.have.jsonSchema(schema)` | | Throws unless the JSON body matches the [JSON Schema](#json-schema). |
| `to.be.ok`, `to.be.success` | | Throws unless the status is 2xx (a property, not a call; so are the ones below). |
| `to.be.info`, `redirection`, `clientError`, `serverError`, `error` | | 1xx, 3xx, 4xx, 5xx, and 4xx or 5xx. |
| `to.be.created`, `accepted`, `noContent`, `badRequest`, `unauthorized`, `forbidden`, `notFound`, `rateLimited` | | 201, 202, 204, 400, 401, 403, 404, 429. |
| `to.be.json`, `to.be.withBody` | | The body parses as JSON; the body is non-empty. |
| `to.not.…` | | Negates the assertion that follows: `pf.response.to.not.be.error`. |

```javascript
pf.test("Created", () => {
    pf.response.to.be.created;
    pf.response.to.have.header("Location");
    pf.response.to.have.jsonBody("data.id");
    pf.response.to.have.jsonBody("data.status", "active");
});
```

### Changing the response

`setBody`, `setStatus` and the HeaderList methods on `pf.response.headers` change the response. `code`, `status`, `text()`, `json()` and the assertions see the change at once, later post-response steps see the changed response, and it becomes the send's response. The response as received is kept next to it. A script that changes nothing costs nothing extra.

The new body is stored as UTF-8 text, its content type comes from the `Content-Type` header, and a `Content-Length` header is updated to the new size. Changing only headers or the status keeps the received body bytes. Timing, size and the request as sent are those of the real response.

```javascript
// Unwrap an API envelope so later steps and the viewer see the payload.
const { data } = pf.response.json();
pf.response.setBody(data);
pf.response.headers.upsert({ key: "Content-Type", value: "application/json" });
pf.response.headers.remove("Set-Cookie");
```

## pf.test

`pf.test(name, fn)` runs `fn` at once. The test passes if `fn` returns without throwing and fails with the thrown error's message otherwise. Results appear in the response's Tests tab and in the collection runner. A failed test doesn't stop the script.

An `async` function (or one returning a promise) is recorded when it finishes, and so is one taking a `done` callback (`done()` passes, `done(error)` fails). A test that never finishes fails. `pf.test.skip(name, fn)` doesn't run the test and notes it in the console.

## pf.expect

`pf.expect(value)` starts a Chai-style chain. A failed assertion throws an `AssertionError` with a message like `expected 404 to equal 200`, which fails the surrounding `pf.test`.

### Chain words

These words return the same assertion and only make the chain readable:

`to`, `be`, `been`, `is`, `that`, `which`, `and`, `has`, `have`, `with`, `at`, `of`, `same`, `does`

`not` negates every assertion after it in the chain. `deep` makes a following `equal` or `oneOf` compare deeply, like `eql`: `pf.expect({a: 1}).to.deep.equal({a: 1})` passes.

`include` and `contain` (and `includes`, `contains`) are also words: before `keys` or `members` they make the check a subset one, `pf.expect(obj).to.include.keys("id")`. `any` before `keys` passes with at least one of the keys; `all` (the default) needs every one. `a` and `an` can be words too: `pf.expect(d).to.be.an.instanceOf(Date)`.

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
| `nested.property(path)`, `nested.property(path, v)` | | As `property`, with a path such as `data.items[0].id`. |
| `lengthOf(n)` | `length` | `value.length` (or `value.size`) equals `n`. |
| `match(re)` | `matches` | `re.test(String(value))` |
| `closeTo(n, delta)` | `approximately` | `value` is within `delta` of `n`. |
| `startWith(text)`, `endWith(text)` | | The string starts or ends with `text`. |
| `satisfy(fn)` | | `fn(value)` is truthy. |
| `throw()`, `throw(v)` | `throws`, `Throw` | `value` is a function that throws: anything, an error class, or a message containing `v` (text or a pattern). |
| `NaN`, `finite` | | `value` is `NaN`; `value` is a finite number. |
| `a(type)` | `an` | The type name matches, case-insensitive: `string`, `number`, `boolean`, `object`, `array`, `null`, `regexp`, `undefined`, `function`. |

`true`, `false`, `null`, `undefined`, `ok`, `exist` and `empty` are properties, not calls. `property` continues the chain on the property's value (unless negated), so `pf.expect(body).to.have.property("user").that.has.property("id")` works.

A failed assertion's message shows the value (cut to 120 characters) and what was expected. Chai assertions not listed here are not available.

### JSON Schema

`pf.response.to.have.jsonSchema(schema)` and `pf.expect(value).to.have.jsonSchema(schema)` check a value against a JSON Schema written as a JavaScript object. Supported keywords:

| Applies to | Keywords |
| --- | --- |
| Any value | `type` (a name or a list; `integer` too), `enum`, `const`, `allOf`, `anyOf`, `oneOf`, `not`, `$ref` within the same schema (`#/definitions/…`, `#/$defs/…`), `nullable` (OpenAPI) |
| Numbers | `minimum`, `maximum`, `exclusiveMinimum`, `exclusiveMaximum` (numbers, or draft 4 booleans), `multipleOf` |
| Strings | `minLength`, `maxLength` (in characters), `pattern` |
| Arrays | `items` (one schema, or a list for tuples), `prefixItems`, `additionalItems`, `minItems`, `maxItems`, `uniqueItems`, `contains` |
| Objects | `properties`, `required`, `additionalProperties` (`false` or a schema), `patternProperties`, `minProperties`, `maxProperties` |

`format`, remote `$ref`s, `if` / `then` / `else` and the `dependent…` keywords are not checked. A failure names each problem with its path:

```text
expected response to match the JSON schema: $.items[0].id: expected integer, got string; $: missing required property 'email'
```

```javascript
const schema = {
    type: "object",
    required: ["id", "email"],
    properties: {
        id: { type: "integer", minimum: 1 },
        email: { type: "string", pattern: "@" },
        roles: { type: "array", items: { enum: ["admin", "user"] }, uniqueItems: true },
    },
    additionalProperties: false,
};
pf.test("User matches the schema", () => pf.response.to.have.jsonSchema(schema));
```

```javascript
const body = pf.response.json();
pf.test("User", () => {
    pf.expect(body).to.be.an("object");
    pf.expect(body.id).to.be.a("number").and.above(0);
    pf.expect(body.tags).to.include("admin");
    pf.expect(body.email).to.match(/@example\.com$/);
    pf.expect(body).to.not.have.property("password");
    pf.expect(body.roles).to.have.lengthOf(2);
    pf.expect(body.meta).to.eql({ version: 2 });
});
```

## pf.sendRequest

```javascript
pf.sendRequest(request, callback)
pf.sendRequest(request).then(res => ...)
```

Sends another HTTP request from a script.

`request` is a URL string or an object:

| Field | Description |
| --- | --- |
| `url` | Required. `{{variables}}` are resolved. |
| `method` | Default `GET` (`POST` for a GraphQL body). |
| `header` or `headers` | An array of `{ key, value }` objects or `"Key: value"` strings, a `name → value` object, or a HeaderList. |
| `body` | See below. |
| `auth` | Postman's shape: `{ type: "bearer", bearer: [{ key: "token", value: "..." }] }`. Types: `basic` (`username`, `password`), `bearer` (`token`), `apikey` (`key`, `value`, `in`), `noauth`; the parameters may also be a `name → value` object, or `pf.request.auth`. |
| `timeout` | Milliseconds for this call; it then fails with "pf.sendRequest timed out after N ms." Default: the request timeout in Preferences. |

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

`callback(err, res)` receives `err` (an `Error`, with `res` null) when the send failed, otherwise `err` null and `res`, a response object with the same members as `pf.response`. Without a callback, `pf.sendRequest` returns a promise that resolves to `res` or rejects with `err`. Its `then` and `catch` callbacks run after the rest of the script, before the step ends, so tests and variables they set count.

```javascript
pf.sendRequest({
    url: "{{authUrl}}/token",
    method: "POST",
    auth: { type: "basic", basic: { username: "{{clientId}}", password: "{{clientSecret}}" } },
    body: { mode: "urlencoded", urlencoded: [{ key: "grant_type", value: "client_credentials" }] },
    timeout: 5000,
}).then(res => pf.environment.set("token", res.json().access_token))
  .catch(err => console.error(err.message));
```

```javascript
pf.sendRequest({
    url: "{{baseUrl}}/auth",
    method: "POST",
    header: { "Content-Type": "application/json" },
    body: JSON.stringify({ user: pf.environment.get("user") }),
}, (err, res) => {
    if (err) { console.error(err.message); return; }
    pf.environment.set("token", res.json().token);
});
```

Differences from Postman:

- The call is synchronous: the callback runs before `pf.sendRequest` returns (which then returns `undefined`), and a returned promise is already settled.
- Time spent waiting counts toward the script timeout.
- File paths follow the [file rules](#files-from-scripts). A refused file throws (it doesn't reach the callback), and nothing is sent.
- It can be turned off in Preferences > Scripting (**Allow pf.sendRequest**); calls then throw "pf.sendRequest is disabled in Preferences → Scripting."

## pf.execution.runRequest

```javascript
const res = await pf.execution.runRequest("Log in");
pf.environment.set("token", res.json().access_token);
```

Runs a saved HTTP or GraphQL request of the same collection, by its name or id (`pf.info.requestId`), as if you had sent it: with its auth, its pre-request and post-response scripts and those of its folders. It shares the variables of the calling script, so what it sets is there afterwards.

- It returns a promise of the response (the members of `pf.response`), or calls `callback(err, res)`. The response is `null` when the request skipped itself. A failed send or a script error rejects the promise.
- Two requests of the same name: use the id.
- Its console lines appear in this request's console, prefixed with its name. Its tests run but aren't added to this request's results.
- Requests can call each other five levels deep. A request that asks for input (`{{$prompt}}`) can't be run this way.
- The time counts toward the calling script's timeout, and **Allow pf.sendRequest** turns it off too.

## pf.cookies

The cookies PostFree sends to the request's URL (after a redirect, in a post-response script: the final URL).

| Member | Description |
| --- | --- |
| `get(name)` | The value, or `undefined`. |
| `has(name)` | Whether the cookie is set. |
| `toObject()` | All of them as a `name → value` object. |
| `set(name, value)` | Sets a cookie for the URL's host. Set in a pre-request script, it is sent. |
| `unset(name)` | Removes the cookie. |

Cookies of other hosts can't be read, so Postman's `pm.cookies.jar()` doesn't exist.

## pf.sleep

`pf.sleep(ms)` waits, for polling and rate limits:

```javascript
for (let i = 0; i < 5; i++) {
    const res = await pf.sendRequest(pf.variables.replaceIn("{{baseUrl}}/jobs/1"));
    if (res.json().state === "done") break;
    pf.sleep(1000);
}
```

## pf.sql.query

```javascript
const rows = pf.sql.query('orders', 'select id, status from orders where customer_id = $1', [42]);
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

## pf.visualizer

```javascript
pf.visualizer.set(template, data)
pf.visualizer.clear()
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

Unlike Postman, helpers, partials and whitespace control (`{{~`) are not available, and the template runs no script of its own: there is no `pf.getData`. Other `{{#block}}` names and unbalanced blocks fail the script with an error.

```javascript
const users = pf.response.json().users;
pf.visualizer.set(`
  <table>
    <tr><th>#</th><th>Name</th><th>Admin</th></tr>
    {{#each users}}
      <tr><td>{{@index}}</td><td>{{name}}</td><td>{{#if admin}}yes{{else}}no{{/if}}</td></tr>
    {{else}}
      <tr><td colspan="3">No users</td></tr>
    {{/each}}
  </table>`, { users });
```

## pf.execution.setNextRequest

```javascript
pf.execution.setNextRequest("Login");   // run "Login" next
pf.execution.setNextRequest(null);      // end this iteration
postman.setNextRequest("Login");        // same, legacy form
```

In the [collection runner](collection-runner.md) and in [monitors](monitors.md), the run continues with the request whose name matches exactly (case-sensitive), wherever it is in the run order, including earlier requests. `null` or a name that doesn't exist ends the current iteration. If several calls happen during one request, the last one wins. When you send a single request, the call has no effect.

## pf.execution.skipRequest

```javascript
if (!pf.environment.get("token")) pf.execution.skipRequest();
```

Pre-request scripts only (a post-response call fails the script). The rest of the calling step runs; later pre-request steps, the send and the post-response scripts don't. The result is **Not sent: a pre-request script called pf.execution.skipRequest().** A collection run continues with the next request, and **Stop on error** doesn't stop on a skipped request.

## pf.info

| Member | Type | Description |
| --- | --- | --- |
| `requestName` | string | The request's name. |
| `requestId` | string | The request's id. |
| `eventName` | string | `"prerequest"` or `"test"` (post-response), as in Postman. |
| `iteration` | number | The collection run's iteration, from 0; 0 outside a run. |
| `iterationCount` | number | How many iterations the run has; 1 outside a run. |

```javascript
if (pf.info.iteration === 0) console.log("First pass of", pf.info.requestName);
```

## console

| Method | Line written |
| --- | --- |
| `console.log(...values)` | The values, as is. |
| `console.info(...values)` | Prefixed with `[info]`. |
| `console.warn(...values)` | Prefixed with `[warn]`. |
| `console.error(...values)` | Prefixed with `[error]`. |
| `console.debug(...values)` | Prefixed with `[debug]`. |

Values are joined with spaces. Strings are written as is; objects, arrays, numbers and `null` as JSON; `undefined` as `undefined`; functions as `[Function]`; regular expressions as their source.
