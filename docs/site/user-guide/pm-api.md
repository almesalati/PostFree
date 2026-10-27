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

Standard JavaScript built-ins (`JSON`, `Math`, `Date`, `RegExp`, array and string methods, classes, arrow functions) are available. `require` is not defined and scripts have no access to .NET or the file system.

## pm

| Member | Stage | Description |
| --- | --- | --- |
| `pm.variables` | both | All scopes, narrowest wins. `set` writes the local scope. |
| `pm.environment` | both | The active environment. |
| `pm.collectionVariables` | both | Variables of the request's collection. |
| `pm.globals` | both | Workspace-wide global variables. |
| `pm.iterationData` | both | The current data row of a collection run. |
| `pm.request` | both | The request being sent. Changes made in pre-request scripts are sent. |
| `pm.response` | post-response | The response. `undefined` in pre-request scripts. |
| `pm.test(name, fn)` | both | Records a named test. |
| `pm.expect(value)` | both | Starts an assertion chain. |
| `pm.sendRequest(request, callback)` | both | Sends another HTTP request. |
| `pm.execution.setNextRequest(name)` | both | Picks the next request of a collection run. |

Completion in the editor offers `pm.response`, `pm.test` and `pm.expect` in post-response scripts only, but `pm.test` and `pm.expect` work in either stage.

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
| `url` | string | The URL as entered, `{{variables}}` unresolved. Assign to change it. |
| `method` | string | The HTTP method. Assign to change it; it is upper-cased when sent. |
| `headers` | HeaderList | The request headers, including disabled ones (see below). |
| `body.mode` | string | `none`, `raw`, `json`, `formurlencoded`, `formdata`, `binary` or `graphql`. Assign one of these to change the mode. |
| `body.raw` | string or `null` | The raw body text (for GraphQL, the query). Assign to change it. Setting it while the mode is `none` switches the mode to `raw`. |

Unlike Postman, `pm.request.url` is a plain string, not a URL object. Form fields and file bodies are not exposed.

```javascript
pm.request.headers.upsert({ key: "X-Request-Id", value: pm.variables.replaceIn("{{$guid}}") });
pm.request.url = pm.request.url + "?debug=1";
const body = JSON.parse(pm.request.body.raw);
body.sentAt = new Date().toISOString();
pm.request.body.raw = JSON.stringify(body);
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
| `add(header)` | | Request headers: appends a header, keeping existing ones with this name. |
| `upsert(header)` | | Request headers: sets the value of the first enabled header with this name, or appends one. |
| `remove(name)` | | Request headers: removes every header with this name, enabled or not. |

`add` and `upsert` take `{ key, value }` (optionally `enabled: false` or `disabled: true`) or a `"Key: value"` string.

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
| `to.have.status(code)` | | Throws unless the status matches. A number is compared with `code`, a string with the reason phrase. |
| `to.have.header(name)` | | Throws unless the response has this header. |
| `to.be.ok` | | Throws unless the status is 2xx (a property, not a call). |

```javascript
pm.test("Created", () => {
    pm.response.to.have.status(201);
    pm.response.to.have.header("Location");
});
```

## pm.test

`pm.test(name, fn)` runs `fn` at once. The test passes if `fn` returns without throwing and fails with the thrown error's message otherwise. Results appear in the response's Tests tab and in the collection runner. A failed test doesn't stop the script.

## pm.expect

`pm.expect(value)` starts a Chai-style chain. A failed assertion throws an `AssertionError` with a message like `expected 404 to equal 200`, which fails the surrounding `pm.test`.

### Chain words

These words return the same assertion and only make the chain readable:

`to`, `be`, `been`, `is`, `that`, `which`, `and`, `has`, `have`, `with`, `at`, `of`, `same`, `does`, `deep`

`not` negates every assertion after it in the chain.

> [!WARNING]
> `deep` has no effect. `equal` always compares with `===`, so `pm.expect({a: 1}).to.deep.equal({a: 1})` fails. Use `eql` for deep equality.

### Assertions

| Assertion | Aliases | Passes when |
| --- | --- | --- |
| `equal(v)` | `equals`, `eq` | `value === v` |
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
```

Sends another HTTP request from a script.

`request` is a URL string or an object:

| Field | Description |
| --- | --- |
| `url` | Required. `{{variables}}` are resolved. |
| `method` | Default `GET`. |
| `header` or `headers` | An array of `{ key, value }` objects or `"Key: value"` strings, a `name → value` object, or a HeaderList. |
| `body` | A string; or an object with `raw` (its text is sent); any other object is sent as its JSON text. The body is always sent as raw text. |

`callback(err, res)` receives `err` (an `Error`, with `res` null) when the send failed, otherwise `err` null and `res`, a response object with the same members as `pm.response`.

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

- The call is synchronous: the callback runs before `pm.sendRequest` returns, and the function returns `undefined`.
- Time spent waiting counts toward the script timeout.
- It can be turned off in Preferences > Scripting (**Allow pm.sendRequest**); calls then throw "pm.sendRequest is disabled in Preferences → Scripting."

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
