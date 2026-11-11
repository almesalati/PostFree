# Workspace layout on disk

A PostFree workspace is a folder of plain JSON files, one file per item, laid out so that git diffs, merges and code review work on it like on any other source tree. The folder is usually a git repository (see [Git](../user-guide/git.md)), but nothing in the format depends on git.

All reads and writes of these files go through `WorkspaceStore` in `PostFree.Core.Storage`. This page describes what it produces. The fields inside each file are in the [file reference](files.md); the machine-local `.postfree/` folder is in [Local state](local-state.md).

## Directory tree

```text
<workspace>/
├── .gitignore                     .postfree/
├── workspace.json                 workspace id, name, globals
├── collections/
│   └── <collection>/              one directory per collection
│       ├── folder.json            the collection itself (a root folder)
│       ├── <request>.req.json     requests directly in the collection
│       └── <folder>/              one directory per folder, nested to any depth
│           ├── folder.json
│           └── <request>.req.json
├── environments/
│   ├── <environment>.env.json
│   └── <folder>/                  optional folders of environments, nested to any depth
│       └── <environment>.env.json
├── monitors/
│   └── <monitor>.monitor.json
├── databases/                     SQL client connections, groups, saved queries
├── brokers/
│   ├── <broker>.broker.json       a RabbitMQ broker (message brokers)
│   └── <group>/                   a group of brokers: group.json, then brokers and groups
├── proxmox/
│   ├── <name>.pve.json            a Proxmox VE cluster or node
│   └── <group>/                   a group of connections: group.json, then connections and groups
└── .postfree/                     local only, never committed (see Local state)
```

| Path | Holds | Model type |
| --- | --- | --- |
| `workspace.json` | Workspace id, name and global variables | `WorkspaceInfo` |
| `collections/<name>/folder.json` | A collection: a folder with no parent, plus collection variables | `Folder` |
| `.../<name>/folder.json` below a collection | A folder | `Folder` |
| `.../<name>.req.json` | A request (HTTP, GraphQL, WebSocket or gRPC) | `RequestItem` |
| `environments/[<folder>/]<name>.env.json` | An environment, at the top or in a folder | `EnvironmentModel` |
| `monitors/<name>.monitor.json` | A scheduled collection run | `MonitorModel` |
| `databases/…` | SQL connections, server groups and saved queries ([details](files.md#databases)) | `DbGroup`, `DbConnectionModel`, `SavedQuery` |
| `brokers/[<group>/]<name>.broker.json` | A RabbitMQ broker, in its groups ([details](files.md#message-brokers)) | `BrokerGroup`, `BrokerModel` |
| `proxmox/[<group>/]<name>.pve.json` | A Proxmox VE connection, in its groups ([details](files.md#proxmox-ve)) | `PveGroup`, `PveConnection` |

`collections/` and `environments/` are created with a new workspace. `monitors/`, `databases/`, `brokers/` and `proxmox/` are created when their first item is saved.

A **PostFree bundle** (see [Import and export](../user-guide/import-export.md#postfree-bundles)) is a zip of these files at the same paths, plus `postfree-bundle.json` (`{ "format": "postfree-bundle", "version": 1, "files": n }`). `.postfree/` is never in one.

## How the tree is read

- Every subdirectory of `collections/` that contains a `folder.json` is a collection. Inside a collection or folder, every subdirectory with a `folder.json` is a child folder and every `*.req.json` file is a request in it.
- Directories without a `folder.json` are ignored, as are files that don't match the patterns above.
- Environments are all `*.env.json` files under `environments/`, in subdirectories too: a subdirectory is a folder of environments (it has no file of its own, and an empty one is removed). Monitors are all `monitors/*.monitor.json` files.
- Request files are deserialized in parallel, then attached in directory enumeration order, so the result is deterministic.
- A UTF-8 byte order mark at the start of a hand-edited file is skipped.
- Property names are matched case-insensitively and unknown properties are ignored (System.Text.Json web defaults).
- A file that is not valid JSON makes the whole load fail with a `JsonException`; nothing is skipped silently.

## Names, ids and paths

Directory and file names are for humans. **Identity is the `id` inside each file**, a GUID generated when the item is created. Monitors refer to collections, folders and environments by id, the app indexes items by id, and realtime and git changes are matched by id, so renaming or moving an item never breaks a reference.

The file or directory name is derived from the item's `name`:

1. Every character that is invalid in a file name on the current OS, any of `< > : " / \ | ? *`, and any control character is replaced by `_`.
2. Leading and trailing whitespace and trailing dots are removed.
3. The result is cut to 80 characters (and trimmed again).
4. An empty result becomes `untitled`.
5. If the path is already taken by a file or directory, ` (2)`, ` (3)`, and so on is appended until it is free.

For example, a collection named `Users: API` is stored in `collections/Users_ API/`.

Renaming an item renames its file or directory to match the new name (with the same rules); moving a request or folder moves it under the target folder's directory. A rename that only changes letter case works on case-insensitive file systems too (the directory is moved through a temporary name). Because the name is also stored inside the file, the on-disk name can differ from `name` (for example after de-duplication) without any effect.

## Ordering

Collections, folders and requests carry an integer `seq`. Siblings are sorted by `seq`, then by name (case-insensitive) when two have the same `seq`.

- A new item gets one more than the highest `seq` among its siblings of the same kind. Folders and requests in the same parent are numbered separately.
- An item moved into another folder is appended last there.
- Reordering rewrites `seq` to each sibling's position (0, 1, 2, ...) and saves only the items whose `seq` actually changed.

Environments and monitors have no `seq`; they are listed by name, case-insensitive.

## How files are written

`WorkspaceStore` writes every workspace file the same way:

| Rule | Detail |
| --- | --- |
| Serializer | System.Text.Json with a source-generated context (`ModelJsonContext`), chained in front of the reflection resolver. |
| Naming | camelCase property names, enums as their names (`"Http"`, `"FormData"`). |
| Nulls | Properties that are `null` are omitted. Non-null defaults such as `false`, `0` and empty lists are written. |
| Layout | Indented with two spaces, `\n` line endings on every OS, and a final newline. |
| Escaping | The default System.Text.Json encoder: characters such as `"`, `'`, `<`, `>`, `&` and non-ASCII characters are written as `\uXXXX` escapes. |
| Atomic | The bytes go to `<file>.tmp`, which is then renamed over the target, so a crash never leaves a half-written file. |
| Unchanged bytes skipped | If the file already holds exactly the new bytes, nothing is written: no new modification time for file watchers or git. |
| Batches | Bulk operations such as imports collect their writes and then write each touched file once, in parallel, with the same rules. If the operation fails, none of its files are written. |

These rules make the bytes on disk a function of the content only, so the same workspace written on Windows, macOS and Linux is byte-identical and untouched items never show up in `git status`.

> [!NOTE]
> The JSON format has no version field. Older forms stay readable instead: for example, scripts written as a single string and scripts written as a list of steps are both accepted, and each file is normalized on load and save so an untouched file keeps its bytes (see [Scripts](files.md#scripts)).

## Git-related files

| File | Written by | Content |
| --- | --- | --- |
| `<workspace>/.gitignore` | Workspace creation, only if the file does not exist | `.postfree/` |
| `<workspace>/.postfree/.gitignore` | Opening the workspace, only if missing | `*` (the folder ignores itself, even if the root `.gitignore` lacks the entry) |
| `.git/info/exclude` | When PostFree creates or clones the repository, and before every commit it makes | A `.postfree/` line is appended if missing |

Repositories created or cloned by PostFree also get `core.autocrlf` set to `false`, so the LF bytes on disk are exactly the committed bytes.

## Workspace lock

While a workspace is open, the app holds `.postfree/open.lock` open with no sharing. A second window or app instance that tries to open the same workspace can't acquire the lock and shows that the workspace is open in another window. This prevents two writers racing on drafts, the git index or monitors. The operating system releases the handle when the process exits, so a crash never leaves a stale lock.

## The format is pinned by a test

`StorageTests.On_disk_json_is_pinned_and_uses_lf_line_endings` in `tests/PostFree.Core.Tests` builds a workspace with every file type, then compares the bytes on disk with a reference serializer that spells out the format options without the source-generated context. It also checks that files contain no `\r`, that property names are camelCase and enums are strings (`"kind": "Grpc"`), that null properties are omitted, and that a request survives a save and load unchanged. `Saves_are_atomic_and_skip_unchanged_files` in the same class checks the unchanged-bytes skip, that no `.tmp` file is left behind, and that a file with a byte order mark still loads.

The test fails if the serializer options or the source-generated context drift from the reference. Renaming or removing a model property changes the format for existing files as well, so treat the model classes in `PostFree.Core.Model` as part of the contract.
