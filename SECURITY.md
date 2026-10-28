# Security policy

## Supported versions

Security fixes go into the latest release. Please check that the problem still happens on the [latest release](https://github.com/almesalati/PostFree/releases/latest) or on `main`.

## Reporting a vulnerability

Please report vulnerabilities privately, not in a public issue:

1. Open the repository's **Security** tab and choose **Report a vulnerability** (GitHub private vulnerability reporting).
2. Describe the problem, the affected component and version, and the steps to reproduce it. A proof of concept helps.

PostFree is maintained by one person, so please be patient: you'll get an acknowledgement within 7 days, and a fix or a plan as soon as possible after that. Once a fix is released, the advisory is published with credit to you, unless you'd rather stay anonymous.

## Scope

Reports are especially welcome for:

- **The collaboration server:** authentication and tokens, workspace roles and invites, the git endpoint (`git http-backend` proxy), the realtime hub, hosted mocks and monitors.
- **The desktop app:** how secrets, cookies and OAuth tokens are stored locally (`.postfree/` and the OS keyring), the local mock server, and the local MCP server and its token.
- **Workspace files:** anything that makes opening, importing or syncing an untrusted workspace or collection run code or leak data beyond what its scripts are documented to do.
