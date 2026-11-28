# File reference

This page lists every field of every workspace file. The classes live in `PostFree.Core.Model` (`Model.cs`) and are serialized by `WorkspaceStore` (see [Workspace layout](index.md) for where each file lives and how it is written).

## Serialization rules

These rules apply to every file on this page:

- Property names are the C# property names in camelCase (`DisabledParams` → `disabledParams`, `GraphQLVariables` → `graphQLVariables`).
- Enums are written as their member names, for example `"Http"`, `"FormUrlEncoded"`, `"OAuth2"`.
- Properties whose value is `null` are omitted. Every other value is written, including `false`, `0`, `""` and empty lists. The one exception is `grpc.skipTlsVerify`, which is written only when `true`.
- Ids are GUIDs in the standard `8-4-4-4-12` form.
- On read, a missing property takes the default listed in the tables below, property names match case-insensitively, and unknown properties are ignored.

In the tables, "Default" is the value a new item gets and the value used when the property is missing from the file.

## workspace.json

One per workspace, at the root. Model: `WorkspaceInfo`.

| Field | Type | Meaning | Default |
| --- | --- | --- | --- |
| `id` | GUID | Workspace id. The link between a local folder and a server workspace is not stored here but in the app settings (see [Local state](local-state.md#application-data)). | new GUID |
| `name` | string | Display name. | `""` |
| `globals` | [key-value](#key-value-rows) list | Global variables, the widest variable scope. | `[]` |

```json
{
  "id": "d17200dd-b6f6-44ec-b0ba-16303211b836",
  "name": "Acme API",
  "globals": [
    {
      "key": "region",
      "value": "eu",
      "enabled": true,
      "isFile": false
    }
  ]
}
```

## Common tree item fields

Collections, folders and requests share these fields (base class `TreeItem`). In the files they come after the fields specific to the item type.

| Field | Type | Meaning | Default |
| --- | --- | --- | --- |
| `id` | GUID | Identity of the item. References and sync use it, not the file name. | new GUID |
| `name` | string | Display name; the file or directory name is derived from it. | `""` |
| `seq` | integer | Sort position among siblings (see [Ordering](index.md#ordering)). | `0` |
| `description` | string | Free-text description. Omitted when not set. | `null` |
| `auth` | [auth](#auth) object | Authentication for this item. | `{"type": "Inherit", "values": {}}` |
| `scripts` | [scripts](#scripts) object | Pre-request and post-response scripts. | `{}` |

## folder.json

A collection is a folder with no parent: `collections/<name>/folder.json`. A folder is any `folder.json` in a subdirectory of a collection. Model: `Folder`.

| Field | Type | Meaning | Default |
| --- | --- | --- | --- |
| `variables` | [key-value](#key-value-rows) list | Collection variables. Only used on the collection (root folder); written as `[]` on folders. | `[]` |
| *common fields* | | See [Common tree item fields](#common-tree-item-fields). | |

The child folders and requests are not listed in the file; they are the subdirectories and `*.req.json` files next to it.

```json
{
  "variables": [
    {
      "key": "baseUrl",
      "value": "https://api.example.com",
      "enabled": true,
      "isFile": false
    }
  ],
  "id": "a6f3bb91-48dd-4d0a-8af5-c480650e2aaa",
  "name": "Users API",
  "seq": 0,
  "description": "User endpoints",
  "auth": {
    "type": "Bearer",
    "values": {
      "token": "{{token}}"
    }
  },
  "scripts": {
    "preRequest": "pf.variables.set(\u0027ts\u0027, Date.now());"
  }
}
```

## Request files (*.req.json)

One file per request, in its collection's or folder's directory. Model: `RequestItem`.

| Field | Type | Meaning | Default |
| --- | --- | --- | --- |
| `kind` | `Http`, `GraphQL`, `WebSocket`, `Grpc` | Request type. | `Http` |
| `method` | string | HTTP method. A GraphQL request is always sent as POST. Written for every kind. | `GET` (`POST` for new GraphQL requests) |
| `url` | string | HTTP and GraphQL: the URL, including the enabled query parameters. WebSocket: the `ws://` or `wss://` URL. gRPC: the host address, for example `https://localhost:5001`. | `""` |
| `disabledParams` | [key-value](#key-value-rows) list | Disabled query parameters. The URL holds only the enabled ones, so disabled rows are kept here with their `index`. Omitted when there are none. | `null` |
| `headers` | [key-value](#key-value-rows) list | HTTP headers, WebSocket handshake headers, or gRPC metadata. | `[]` |
| `body` | [body](#body) object | Request body. | `{"mode": "None", "form": []}` |
| `examples` | [example](#examples) list | Saved responses, also served by mock servers. | `[]` |
| `responseSchemas` | [response schema](#response-schemas) list | JSON Schemas of the responses by status. Omitted when there are none. | `null` |
| `webSocket` | [WebSocket](#websocket) object | WebSocket settings. Present on WebSocket requests. | `null` |
| `grpc` | [gRPC](#grpc) object | gRPC settings. Present on gRPC requests. | `null` |
| *common fields* | | See [Common tree item fields](#common-tree-item-fields). | |

```json
{
  "kind": "Http",
  "method": "GET",
  "url": "{{baseUrl}}/users/42?expand=roles",
  "disabledParams": [
    {
      "key": "debug",
      "value": "1",
      "enabled": false,
      "isFile": false,
      "index": 1
    }
  ],
  "headers": [
    {
      "key": "Accept",
      "value": "application/json",
      "enabled": true,
      "isFile": false
    }
  ],
  "body": {
    "mode": "None",
    "form": []
  },
  "examples": [
    {
      "name": "OK",
      "status": 200,
      "headers": [
        {
          "key": "Content-Type",
          "value": "application/json",
          "enabled": true,
          "isFile": false
        }
      ],
      "body": "{\u0022id\u0022: 42}"
    }
  ],
  "id": "ea25d5c8-bbc6-48aa-a858-5c8454cac8f7",
  "name": "Get user",
  "seq": 0,
  "auth": {
    "type": "Inherit",
    "values": {}
  },
  "scripts": {
    "postResponseSteps": [
      {
        "name": "status",
        "code": "pf.test(\u0027ok\u0027, () =\u003E pf.response.to.have.status(200));",
        "enabled": true
      },
      {
        "name": "save id",
        "code": "pf.environment.set(\u0027id\u0027, pf.response.json().id);",
        "enabled": false
      }
    ]
  }
}
```

## Key-value rows

Variables, headers, query parameters, form fields and example headers all use the same row type, `KeyValue`.

| Field | Type | Meaning | Default |
| --- | --- | --- | --- |
| `key` | string | Name. | `""` |
| `value` | string | Value. For a form-data file row, the file path. | `""` |
| `enabled` | boolean | Disabled rows are kept but not sent or resolved. | `true` |
| `isFile` | boolean | Form-data only: `value` is a file path to upload. | `false` |
| `description` | string | Free-text description. Omitted when not set. | `null` |
| `contentType` | string | Form-data only: this part's Content-Type. When not set, text parts are `text/plain` and file parts are guessed from the file extension. | `null` |
| `index` | integer | `disabledParams` only: the row's position among all query parameters, so it returns to its place when re-enabled. | `null` |

## Auth

The `auth` object on every collection, folder and request (`AuthConfig`).

| Field | Type | Meaning | Default |
| --- | --- | --- | --- |
| `type` | `Inherit`, `None`, `Basic`, `Bearer`, `ApiKey`, `Digest`, `Ntlm`, `OAuth2` | Auth scheme. `Inherit` walks up to the parent folder and collection; the first non-`Inherit` value wins, and if nothing is set the request uses `None`. | `Inherit` |
| `values` | object of string to string | Scheme settings, keyed as below. Values may contain `{{variables}}`. | `{}` |

Keys used in `values`, by type:

| Type | Keys |
| --- | --- |
| `Basic` | `username`, `password` |
| `Bearer` | `token` |
| `ApiKey` | `key` (header or parameter name), `value`, `in` (`query` sends it as a query parameter; anything else sends it as a header) |
| `Digest` | `username`, `password` |
| `Ntlm` | `username`, `password`, `domain` |
| `OAuth2` | `grantType` (`client_credentials`, `password` or `authorization_code`; default `client_credentials`), `authUrl`, `tokenUrl`, `clientId`, `clientSecret`, `scope`, `redirectUri`, `accessToken` (used as is when set; otherwise a token is fetched), and `username` / `password` for the password grant |

```json
"auth": {
  "type": "ApiKey",
  "values": {
    "key": "X-Api-Key",
    "value": "{{apiKey}}",
    "in": "header"
  }
}
```

> [!WARNING]
> Auth values are part of the shared file and are committed with the workspace. Put secrets in a secret environment variable and reference it, as in `{{apiKey}}` above. See [Variables](../user-guide/variables.md) and [Authentication](../user-guide/authentication.md).

## Body

The `body` object of a request (`RequestBody`).

| Field | Type | Meaning | Default |
| --- | --- | --- | --- |
| `mode` | `None`, `Raw`, `Json`, `FormUrlEncoded`, `FormData`, `Binary`, `GraphQL` | Body type. | `None` |
| `raw` | string | `Raw` and `Json`: the body text. `GraphQL`: the query. Omitted when not set. | `null` |
| `graphQLVariables` | string | `GraphQL`: the variables as JSON text. Omitted when not set. | `null` |
| `contentType` | string | Overrides the Content-Type of a `Raw`, `Json` or `Binary` body (defaults: `text/plain`, `application/json`, `application/octet-stream`). Omitted when not set. | `null` |
| `form` | [key-value](#key-value-rows) list | `FormUrlEncoded` and `FormData` fields. Always written, empty for other modes. | `[]` |
| `filePath` | string | `Binary`: path of the file to send. Omitted when not set. | `null` |

Multipart form data:

```json
"body": {
  "mode": "FormData",
  "form": [
    {
      "key": "name",
      "value": "Ann",
      "enabled": true,
      "isFile": false
    },
    {
      "key": "avatar",
      "value": "C:/img/ann.png",
      "enabled": true,
      "isFile": true,
      "contentType": "image/png"
    }
  ]
}
```

GraphQL (a request with `"kind": "GraphQL"`; the query and variables are sent as a JSON POST body):

```json
"body": {
  "mode": "GraphQL",
  "raw": "query($q: String!) { users(q: $q) { id } }",
  "graphQLVariables": "{ \u0022q\u0022: \u0022ann\u0022 }",
  "form": []
}
```

## Scripts

The `scripts` object on every collection, folder and request (`ScriptSet`). Each of the two stages, pre-request and post-response, is stored in one of two forms:

| Field | Type | Meaning |
| --- | --- | --- |
| `preRequest` | string | Pre-request stage as a single script. |
| `test` | string | Post-response stage as a single script (named "test" as in Postman). |
| `preRequestSteps` | step list | Pre-request stage as a list of steps. |
| `postResponseSteps` | step list | Post-response stage as a list of steps. |

A stage that is exactly one enabled, unnamed script is stored as the plain string (`preRequest` or `test`). Anything else (several steps, a named step, a disabled step) is stored as the step list. An empty stage is omitted, so a set with no scripts is `{}`. Each file is normalized this way on load and on save, so only one form per stage is ever written; if a hand-merged file has both, the plain script becomes the first step.

Each step (`ScriptStep`):

| Field | Type | Meaning | Default |
| --- | --- | --- | --- |
| `name` | string | Step name; an unnamed step is shown as "Step n". | `""` |
| `code` | string | JavaScript source. | `""` |
| `enabled` | boolean | Disabled steps are skipped. Steps run in list order. | `true` |

```json
"scripts": {
  "preRequest": "pf.variables.set(\u0027ts\u0027, Date.now());",
  "postResponseSteps": [
    { "name": "status", "code": "pf.test(\u0027ok\u0027, () =\u003E pf.response.to.have.status(200));", "enabled": true },
    { "name": "save id", "code": "pf.environment.set(\u0027id\u0027, pf.response.json().id);", "enabled": false }
  ]
}
```

See [Scripts](../user-guide/scripts.md) and the [pf API](../user-guide/pf-api.md) for what scripts can do.

## Examples

Saved responses of a request (`ResponseExample`). Mock servers answer with them; see [Mocks](../user-guide/mocks.md).

| Field | Type | Meaning | Default |
| --- | --- | --- | --- |
| `name` | string | Example name. | `""` |
| `status` | integer | HTTP status code. | `200` |
| `headers` | [key-value](#key-value-rows) list | Response headers. | `[]` |
| `body` | string | Response body text. Omitted when not set. | `null` |

## Response schemas

The JSON Schemas a request's responses follow (`ResponseSchema`), keyed by status as in OpenAPI. Each example is checked against the schema for its status; see [Examples](../user-guide/http-requests.md#examples).

| Field | Type | Meaning | Default |
| --- | --- | --- | --- |
| `status` | string | `"200"`, a class such as `"2XX"`, or `"default"`. An example uses the schema for its own status, else its class, else `default`. | `"200"` |
| `schema` | object | The JSON Schema, stored as JSON so it diffs line by line. Schema text that isn't valid JSON yet is stored as a string, as typed, until it is fixed. | |

```json
"responseSchemas": [
  {
    "status": "2XX",
    "schema": {
      "type": "object",
      "required": ["id"],
      "properties": { "id": { "type": "integer" } }
    }
  }
]
```

## WebSocket

The `webSocket` object of a WebSocket request (`WebSocketSettings`). The URL is the request's `url` and the handshake headers are its `headers`.

| Field | Type | Meaning | Default |
| --- | --- | --- | --- |
| `messages` | string list | Saved messages that can be sent (or re-sent). | `[]` |
| `subprotocols` | string list | Subprotocols requested in the handshake. | `[]` |

```json
"webSocket": {
  "messages": [
    "{\u0022subscribe\u0022: \u0022users\u0022}"
  ],
  "subprotocols": [
    "json"
  ]
}
```

## gRPC

The `grpc` object of a gRPC request (`GrpcSettings`). The host address is the request's `url` and the metadata is its `headers`.

| Field | Type | Meaning | Default |
| --- | --- | --- | --- |
| `service` | string | Fully qualified service name, for example `greet.Greeter`. | `""` |
| `method` | string | Method name. | `""` |
| `useReflection` | boolean | `true`: discover the schema through server reflection. `false`: use `protoFiles`. | `true` |
| `protoFiles` | string list | `.proto` paths, relative to the workspace root or absolute. | `[]` |
| `message` | string | Request message as JSON. For streaming calls, one JSON message per line. | `"{}"` |
| `plaintext` | boolean | Connect without TLS. | `false` |
| `importPaths` | string list | Extra directories that `.proto` imports resolve against, relative to the workspace root or absolute. Omitted when there are none. | `null` |
| `timeoutSeconds` | integer | Deadline for unary and server-streaming calls. Omitted means 30 seconds; `0` means no deadline. | `null` |
| `skipTlsVerify` | boolean | Accept any server certificate (local development). Written only when `true`. | `false` |

```json
"grpc": {
  "service": "greet.Greeter",
  "method": "SayHello",
  "useReflection": true,
  "protoFiles": [],
  "message": "{ \u0022name\u0022: \u0022Ann\u0022 }",
  "plaintext": false
}
```

## Environment files (*.env.json)

A folder of environments may have a `folder.vars.json`: `{ "variables": [ … ] }`, the same rows as an environment's, shared by every environment in the folder and its subfolders (an environment's own variable, or an inner folder's, wins). Model: `EnvironmentFolderVariables`.

One file per environment in `environments/`, or in a folder under it (`environments/staging/eu/Frankfurt.env.json`). The folder is the file's place, not a field: moving an environment to another folder moves the file, and a folder left empty is removed. Model: `EnvironmentModel`.

| Field | Type | Meaning | Default |
| --- | --- | --- | --- |
| `id` | GUID | Environment id; monitors and local state refer to it. | new GUID |
| `name` | string | Display name. | `""` |
| `variables` | variable list | The environment's variables. | `[]` |

Each variable (`EnvVariable`):

| Field | Type | Meaning | Default |
| --- | --- | --- | --- |
| `key` | string | Variable name. | `""` |
| `value` | string | The shared ("initial") value, committed with the workspace. Empty for secrets. | `""` |
| `secret` | boolean | The real value is kept only on each machine, encrypted, in local state, and is never written to this file. | `false` |
| `enabled` | boolean | Disabled variables are not resolved. | `true` |

Per-machine "current values", which override `value`, are not in this file either; they live in `.postfree/state.json` (see [Local state](local-state.md)).

```json
{
  "id": "e427ed4b-a24e-4d5a-913b-10d3dcadc456",
  "name": "Staging",
  "variables": [
    {
      "key": "baseUrl",
      "value": "https://staging.example.com",
      "secret": false,
      "enabled": true
    },
    {
      "key": "token",
      "value": "",
      "secret": true,
      "enabled": true
    }
  ]
}
```

## Databases

The SQL client's connections, server groups, saved queries and diagrams live under `databases/` (models in `PostFree.Core.Sql`; see [Databases](../user-guide/databases.md)):

```text
databases/
  Production/                 a server group: a directory with a group.json
    group.json
    orders.conn.json          a connection
    Top customers.sql         a saved query
    orders.erd.json           a diagram
    Reports/                  groups nest
      group.json
  local.conn.json             a connection outside any group
```

Names on disk follow the item's name (a rename moves the file or directory); identity is the `id` inside.

**group.json** (`DbGroup`): `id`, `name`, `seq` (order among its siblings).

**\*.conn.json** (`DbConnectionModel`):

| Field | Type | Meaning | Default |
| --- | --- | --- | --- |
| `id` | GUID | Connection id; saved queries and local state refer to it. | new GUID |
| `name` | string | Display name; scripts find the connection by it (`pf.sql.query`). | `""` |
| `engine` | `Postgres` \| `Sqlite` | The database engine. | `Postgres` |
| `host`, `port`, `database`, `username` | string, number | PostgreSQL server; may hold `{{variables}}`. | omitted |
| `sslMode` | `Prefer` \| `Disable` \| `Allow` \| `Require` \| `VerifyCA` \| `VerifyFull` | PostgreSQL SSL mode. | omitted (Prefer) |
| `file` | string | SQLite database file, absolute or relative to the workspace. | omitted |
| `options` | string | Extra connection-string keywords. | omitted |
| `readOnly` | boolean | Read-only connection. | `false` |
| `seq` | number | Order among its siblings. | `0` |
| `settings` | object | Advanced settings (timeouts, SSL files, pooling, behaviour, SQLite pragmas); omitted while all are at their defaults. | omitted |

The password and the SSL key passphrase are never in this file: they are stored per machine, encrypted, in `.postfree/state.json` under the connection's id.

**\*.sql** (`SavedQuery`): the SQL as typed (LF line endings, one final newline), after one header line that keeps the file valid SQL:

```sql
-- postfree:query {"id":"7c0e…","connectionId":"1111…","database":"orders"}
select * from customers order by revenue desc limit 10
```

A `.sql` file without the header (added by hand) gets a new id when loaded.

### Diagrams (*.erd.json)

A [database diagram](../user-guide/erd.md) is a file `<name>.erd.json` in the directory of its connection's group (model `ErdDiagram` in `PostFree.Core.Erd`). Lists are kept sorted (tables by key, notes and areas by id) and coordinates are whole numbers, so moving one table changes two lines of a diff. Tables are identified by their key (`schema.table`; on SQLite just the table name), notes and areas by their id, never by position in a list.

| Field | Type | Meaning | Default |
| --- | --- | --- | --- |
| `id` | GUID | Diagram id; the session file refers to it. | new GUID |
| `connectionId` | GUID | The connection drawn. Omitted for a model-first diagram. | omitted |
| `database` | string | PostgreSQL database. | omitted |
| `engine` | `Postgres` \| `Sqlite` | The engine (for a model-first diagram, the one its DDL is written for). | `Postgres` |
| `schemas` | string[] | Schemas read from the database; omitted: every user schema. | omitted |
| `hiddenSchemas` | string[] | Schemas not drawn. | omitted |
| `colorBy` | `Schema` \| `Table` | Tables take their schema's colour, or the colour picked for them. | `Schema` |
| `snapToGrid` | boolean | Drops snap to the 10-unit grid. | `true` |
| `tables` | object[] | Placements: `table` (key), `x`, `y`, `color` (a palette name: `blue`, `green`, `orange`, `purple`, `teal`, `pink`, `red`, `gray`; omitted: default), `collapsed` (keys only; omitted when false). | `[]` |
| `notes` | object[] | Sticky notes: `id`, `x`, `y`, `width`, `height`, `text`, `color`. | `[]` |
| `areas` | object[] | Titled regions: `id`, `x`, `y`, `width`, `height`, `title`, `color`. | `[]` |
| `model` | object | Model-first: the model. Connected: the pending design (changes not applied to the database yet); omitted when there is none. | omitted |

`model.tables[]`: `schema`, `name`, `isView` (omitted when false), `comment`, `was` (the table's name in the database; a different `name` is a rename; omitted for a new table), `columns`, `foreignKeys`, `indexes`, `checks`.

- A column: `name`, `type`, `notNull`, `default`, `primaryKey`, `unique` (a one-column unique constraint), `identity` (PostgreSQL identity, SQLite autoincrement), `comment`, `was`. Flags are omitted when false.
- A foreign key: `name`, `columns`, `refSchema`, `refTable`, `refColumns`, `onDelete` and `onUpdate` (`NoAction`, `Restrict`, `Cascade`, `SetNull`, `SetDefault`; omitted for `NoAction`).
- An index: `name`, `columns` (names or expressions), `unique`, `method` (PostgreSQL access method other than btree), `constraint` (a UNIQUE constraint of several columns rather than an index; omitted when false).
- A check: `name`, `expression`.

```json
{
  "id": "1111…",
  "connectionId": "6666…",
  "database": "shop",
  "engine": "Postgres",
  "schemas": [
    "public"
  ],
  "colorBy": "Schema",
  "snapToGrid": true,
  "tables": [
    {
      "table": "public.customer",
      "x": 0,
      "y": 0,
      "color": "green"
    },
    {
      "table": "public.orders",
      "x": 300,
      "y": 40,
      "collapsed": true
    }
  ],
  "notes": [],
  "areas": []
}
```


## Message brokers

Each RabbitMQ broker is one file under `brokers/`, named after the broker (a rename moves it): `brokers/<name>.broker.json` (`BrokerModel` in `PostFree.Core.Brokers`; see [Message brokers](../user-guide/message-brokers.md)). Brokers can sit in groups: a group is a directory with a `group.json` (`BrokerGroup`: `id`, `name`, `seq`, as a [database group](#databases), and optionally `defaultApiUrl`, `defaultUsername`, `defaultVhost` for new brokers made in it), holding brokers and other groups. A directory without `group.json` is ignored. Moving a broker or group moves its file or directory.

| Field | Type | Meaning | Default |
| --- | --- | --- | --- |
| `id` | GUID | Broker id; local state and the session refer to it. | new GUID |
| `name` | string | Display name. | `""` |
| `apiUrl` | string | Management API base URL; may hold `{{variables}}`. | `http://localhost:15672` |
| `amqpUrl` | string | AMQP URL (`amqp://` or `amqps://`); omitted: the API host on 5672 (5671 for https). | omitted |
| `username` | string | The user to sign in as. | omitted |
| `vhost` | string | The virtual host the lists start on; omitted: all. | omitted |
| `tlsSkipVerify` | boolean | Accept any TLS certificate. | `false` |
| `caCertificate` | string | A PEM CA certificate to trust, absolute or relative to the workspace. | omitted |
| `seq` | number | Order in the pane. | `0` |

```json
{
  "id": "11111111-2222-3333-4444-555555555555",
  "name": "orders-bus",
  "apiUrl": "https://{{rabbitHost}}:15671",
  "amqpUrl": "amqps://{{rabbitHost}}:5671",
  "username": "ops",
  "vhost": "orders",
  "tlsSkipVerify": false,
  "caCertificate": "certs/ca.pem",
  "seq": 0
}
```

The password is never in this file: it is stored per machine, encrypted, in `.postfree/state.json` under the broker's id.

## Proxmox VE

The [Proxmox VE pane](../user-guide/proxmox.md) reads these files. Each Proxmox VE connection (a cluster or a single node) is one file under `proxmox/`, named after the connection (a rename moves it): `proxmox/<name>.pve.json` (`PveConnection` in `PostFree.Core.Proxmox`). Connections can sit in groups: a group is a directory with a `group.json` (`PveGroup`: `id`, `name`, `seq`), holding connections and other groups. A directory without `group.json` is ignored. Moving a connection or group moves its file or directory.

| Field | Type | Meaning | Default |
| --- | --- | --- | --- |
| `id` | GUID | Connection id; local state and the session refer to it. | new GUID |
| `name` | string | Display name. | `""` |
| `url` | string | The API address, such as `https://pve.lan:8006` (port 8006 when none is given); may hold `{{variables}}`. | `https://localhost:8006` |
| `user` | string | The user with its realm, such as `root@pam`. | `root@pam` |
| `auth` | string | `Password` (a ticket from the user's password) or `ApiToken`. | `Password` |
| `tokenId` | string | The API token's id (the part after `!`), for `ApiToken`. | omitted |
| `fingerprint` | string | The SHA-256 fingerprint (`AA:BB:…`) of the server certificate trusted although no system root signs it (Proxmox's self-signed one). Not secret. | omitted |
| `nodeHosts` | object: node name → host id | The host (`hosts/…/*.host.json`) to open SSH sessions on a node with. | `{}` |
| `hostsFolderId` | GUID | The hosts folder the guests are synced into. | omitted |
| `seq` | number | Order in the pane. | `0` |

```json
{
  "id": "11111111-2222-3333-4444-555555555555",
  "name": "homelab",
  "url": "https://{{pveHost}}:8006",
  "user": "root@pam",
  "auth": "ApiToken",
  "tokenId": "postfree",
  "fingerprint": "AB:CD:EF",
  "nodeHosts": {
    "server": "22222222-2222-3333-4444-555555555555"
  },
  "hostsFolderId": "33333333-2222-3333-4444-555555555555",
  "seq": 0
}
```

The password or token secret is never in this file: it is stored per machine, encrypted, in `.postfree/state.json` under the connection's id.

### Cloud-init profiles

The [cloud-init builder](../user-guide/proxmox.md#cloud-init-builder)'s profiles are `proxmox/cloud-init/<name>.cloudinit.json` (`PveCloudProfile`), shared by every connection. The directory has no `group.json`, so it isn't a group. A profile never holds a password.

| Field | Type | Meaning | Default |
| --- | --- | --- | --- |
| `id` | GUID | Profile id. | new GUID |
| `name` | string | Display name; the snippet is `postfree-<name as a slug>.yaml`. | `""` |
| `timezone`, `locale` | string | `Europe/Berlin`, `en_US.UTF-8`. | omitted (the image's) |
| `user` | string | The user to create (with the image's default user kept); omitted: the keys go to the default user. | omitted |
| `sudo` | bool | The user may sudo without a password. | `true` |
| `shell` | string | The user's shell. | `/bin/bash` |
| `groups` | string | Extra groups, comma-separated. | omitted |
| `sshKeys` | string[] | OpenSSH public keys. | `[]` |
| `packageUpdate`, `packageUpgrade` | bool | Update the package lists; upgrade every package. | `true`, `false` |
| `packages` | string[] | Packages to install. | `[]` |
| `guestAgent` | bool | Install and start `qemu-guest-agent`. | `true` |
| `sshPasswordAuth`, `disableRoot` | bool | SSH sign-in with a password; no SSH sign-in as root. | `false`, `true` |
| `files` | object[] | Files to write: `path`, `content`, `permissions` (`0644`), `owner` (`root:root`). | `[]` |
| `runCmd` | string[] | Commands run once at the end of the first boot. | `[]` |
| `reboot` | bool | Reboot when done. | `false` |
| `extra` | string | More cloud-config YAML, merged over the rest (lists add up, maps merge, values replace). | omitted |
| `seq` | number | Order in menus. | `0` |

## Script library

The [script library](../user-guide/script-library.md) is the `scripts/` folder: plain files in folders of any depth, no JSON.

| File | Meaning |
| --- | --- |
| `scripts/<path>.js` | A JavaScript module; request scripts load it with `require('scripts/<path>')`. |
| `scripts/<path>.sql` | A SQL script. When saved from a query tab its first line is `-- postfree:query {"id":…,"connectionId":…,"database":…}`, as in a saved query; a file without that line opens without a connection. |

Files are UTF-8 without a BOM, with LF line endings. Other files and names starting with `.` are ignored. Git keeps a folder only once it holds a file, so an empty folder stays on your computer.

## Ansible

[Ansible](../user-guide/ansible.md) projects are the `ansible/` folder, as plain Ansible files that `ansible-playbook` runs as they are.

| File | Meaning |
| --- | --- |
| `ansible/<name>.yml` | A playbook: a list of plays. `requirements.yml` and `galaxy.yml` aren't playbooks. |
| `ansible/<folder>/…/<name>.yml` | A playbook in a folder (any depth). Folders named like Ansible's own (`roles`, `inventory`, `group_vars`, `host_vars`, `vars`, `tasks`, `files`, `templates`, plugin folders…) aren't playbook folders, and in a folder only YAML that is a list counts, so a vars file there isn't taken for a playbook. Runs find `roles/` through `ANSIBLE_ROLES_PATH`, so a playbook in a folder uses the same roles. |
| `ansible/inventory/<name>.yml` | A YAML inventory: `all:` with `hosts`, `vars` and `children` groups. |
| `ansible/roles/<name>/tasks/main.yml`, `handlers/main.yml` | A role's tasks and handlers. |
| `ansible/roles/<name>/defaults/main.yml`, `vars/main.yml` | A role's variables. |
| `ansible/roles/<name>/templates/…`, `files/…` | A role's templates and files, as they are. |

PostFree writes them deterministically: `---` first, two-space indents with lists indented under their key, no line folding, multi-line strings as literal blocks (`|`), and a string that YAML would read as something else (`yes`, `0644`, `{{ x }}`) double-quoted. A value read from a file keeps its quoting, keys keep their order, and a key added by the builder goes where Ansible's docs put it. The file's leading comment block is kept; other comments, anchors and aliases are not. Files are UTF-8 without a BOM, with LF line endings, and are only written when their bytes change. Run settings and remembered passwords live in `.postfree/state.json`, never in `ansible/`.

## Monitor files (*.monitor.json)

One file per monitor in `monitors/`. A monitor is a scheduled run of a collection, run by the server and by the desktop app while the workspace is open. Model: `MonitorModel`. See [Monitors](../user-guide/monitors.md).

| Field | Type | Meaning | Default |
| --- | --- | --- | --- |
| `id` | GUID | Monitor id. | new GUID |
| `name` | string | Display name. | `""` |
| `collectionId` | GUID | The collection to run. | all zeros (set on creation) |
| `folderId` | GUID | Optional: run only this folder of the collection. Omitted when not set. | `null` |
| `environmentId` | GUID | Optional: the environment to run with. Omitted when not set. | `null` |
| `intervalMinutes` | integer | Minutes between runs. | `60` |
| `enabled` | boolean | Disabled monitors don't run. | `true` |

```json
{
  "id": "b35657db-20a8-41bc-971d-fecea8c8feac",
  "name": "Nightly",
  "collectionId": "a6f3bb91-48dd-4d0a-8af5-c480650e2aaa",
  "environmentId": "e427ed4b-a24e-4d5a-913b-10d3dcadc456",
  "intervalMinutes": 1440,
  "enabled": true
}
```
