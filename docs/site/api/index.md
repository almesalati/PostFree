# PostFree.Core API reference

`PostFree.Core` is the UI-free library behind both the desktop app and the collaboration server. It targets .NET 10 and has no UI dependency. These pages are generated from its public types and XML doc comments.

Every `await` inside the library uses `ConfigureAwait(false)`, so it is safe to call from a UI thread as long as you `await` the result rather than blocking on it.

| Namespace | Contents |
|---|---|
| <xref:PostFree.Core.Model> | The on-disk workspace model: collections, folders, requests, environments, monitors. See [File reference](../workspace-format/files.md). |
| <xref:PostFree.Core.Storage> | `WorkspaceStore` (reads and writes workspace files), response history, the workspace lock. |
| <xref:PostFree.Core.Http> | `HttpEngine`, variable resolution, auth, cookies, local state and secrets, dynamic variables, WebSocket sessions. |
| <xref:PostFree.Core.Scripting> | The `pm.*` script engine, script completions, and the request, collection and monitor runners. |
| <xref:PostFree.Core.Grpc> | Dynamic gRPC: schema from server reflection or `.proto` files, message templates, calls. |
| <xref:PostFree.Core.Git> | `GitSync` and related types. Every git operation in PostFree goes through here. |
| <xref:PostFree.Core.Import> | Import format detection (`ImportDetector`) and the Postman and cURL converters. Insomnia and OpenAPI conversion is internal and reached through `ImportDetector`. |
| <xref:PostFree.Core.Mocks> | Mock matching and the local mock server. |
| <xref:PostFree.Core.CodeGen> | Code snippet generation. |
| <xref:PostFree.Core.Text> | JSON filtering, fuzzy matching, key-value bulk edit, text and request diffs. |
| <xref:PostFree.Core.Server> | Server DTOs, the REST client `PostFreeClient` and the realtime client. |
