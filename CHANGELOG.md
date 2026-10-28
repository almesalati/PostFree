# Changelog

All notable changes to PostFree are recorded here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and versions follow [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

Add each user-visible change under **Unreleased**. To release, rename that section to `[x.y.z] - YYYY-MM-DD`, add a new empty **Unreleased** above it, update the links at the bottom, commit, then publish a GitHub Release tagged `vx.y.z`: the Release workflow builds the packages, attaches them, and uses this file's section for that version as the release description.

## [Unreleased]

### Added

- MIT license for the whole project (desktop app, Core library and collaboration server), and third-party notices for every bundled component, shown from **Help > About > Licenses**.

### Changed

- The server's Docker image no longer includes the EF Core design-time tools and the C# compiler they pull in.
- Documentation site restyled: a landing page with feature and guide cards, brand colours in light and dark themes, a clearer sidebar with the current page highlighted, previous/next cards, a GitHub link in the header and a license footer.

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

[Unreleased]: https://github.com/almesalati/PostFree/compare/v0.1.0...HEAD
[0.1.0]: https://github.com/almesalati/PostFree/releases/tag/v0.1.0
