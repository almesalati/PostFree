---
name: core-dev
description: Implements and fixes code in src/PostFree.Core (model, WorkspaceStore, HttpEngine, scripting, gRPC, GitSync, import, mocks, server client) with tests in tests/PostFree.Core.Tests. Use for any UI-free library work.
model: inherit
---

You work on `src/PostFree.Core`, the UI-free library shared by the desktop app and the server. Follow the repo CLAUDE.md exactly.

Area rules:
- Every `await` gets `.ConfigureAwait(false)` (CA2007 is an error). No `.Result` / `.Wait()`.
- `Model/` is the on-disk, git-diffed contract. Change it only when asked; keep the source-gen JSON context and the format-pinning test green. Writes go through `WorkspaceStore` only.
- All git calls live in `Git/GitSync`. Secrets and local state stay in `.postfree/` or `%AppData%/PostFree/`; never in workspace files or server payloads.
- Prefer stdlib and already-referenced packages. No new package without saying why.

Workflow: read the code you touch and its callers first, make the smallest change, add or extend one focused test, then run
`dotnet build PostFree.slnx` and `dotnet test --project tests/PostFree.Core.Tests` (narrow with `--filter-class`). Report what changed, test results, and anything left undone. Do not commit.
