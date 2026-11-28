---
_layout: landing
title: PostFree documentation
---

<div class="pf-hero">
  <span class="pf-logo" role="img" aria-label="PostFree logo"></span>
  <h1>The API client that is <span class="pf-gradient-text">yours</span></h1>
  <p class="pf-lead">HTTP, GraphQL, WebSocket and gRPC in a fast desktop app for Windows, macOS and Linux. Fully offline, with workspaces stored as a git repo of plain JSON and an optional self-hosted server for teams.</p>
  <div class="pf-actions">
    <a class="btn pf-btn-primary" href="user-guide/install.md">Get started <i class="bi bi-arrow-right"></i></a>
    <a class="btn btn-outline-secondary" href="user-guide/index.md">Read the user guide</a>
    <a class="btn btn-outline-secondary" href="server/deploy.md">Deploy the server</a>
  </div>
  <div class="pf-platforms"><i class="bi bi-windows"></i>Windows <i class="bi bi-apple"></i>macOS <i class="bi bi-ubuntu"></i>Linux</div>
</div>

<h2 class="pf-section">Why PostFree</h2>
<p class="pf-section-lead">Everything you expect from an API client, without the account wall or the cloud lock-in.</p>

<div class="row g-3 mb-5">
  <div class="col-md-6 col-lg-4"><div class="pf-card">
    <span class="pf-icon"><i class="bi bi-git"></i></span>
    <h3>A workspace is a git repo</h3>
    <p>Collections, folders, requests, environments and monitors are plain JSON files, one per item, with stable bytes and LF line endings so they diff and review cleanly.</p>
  </div></div>
  <div class="col-md-6 col-lg-4"><div class="pf-card">
    <span class="pf-icon"><i class="bi bi-shield-lock"></i></span>
    <h3>Local state stays local</h3>
    <p>Secrets, cookies, drafts and response history live in the gitignored <code>.postfree/</code> folder. Secrets are encrypted with the OS keyring and never sent to the server.</p>
  </div></div>
  <div class="col-md-6 col-lg-4"><div class="pf-card">
    <span class="pf-icon"><i class="bi bi-people"></i></span>
    <h3>The server is optional</h3>
    <p>Self-host it for accounts, shared workspaces, invites, live presence, branches and pull requests, hosted mock servers and scheduled monitors.</p>
  </div></div>
  <div class="col-md-6 col-lg-4"><div class="pf-card">
    <span class="pf-icon"><i class="bi bi-diagram-3"></i></span>
    <h3>Every protocol</h3>
    <p>HTTP, GraphQL, WebSocket and gRPC with server reflection, auth helpers, variables and environments, cookies and code snippets.</p>
  </div></div>
  <div class="col-md-6 col-lg-4"><div class="pf-card">
    <span class="pf-icon"><i class="bi bi-code-slash"></i></span>
    <h3>Scripts and automation</h3>
    <p>Pre-request and test scripts with the <code>pf</code> API, the collection runner, local mock servers and monitors.</p>
  </div></div>
  <div class="col-md-6 col-lg-4"><div class="pf-card">
    <span class="pf-icon"><i class="bi bi-box-arrow-in-down"></i></span>
    <h3>Bring your collections</h3>
    <p>Import from Postman, Insomnia, OpenAPI or cURL; export to Postman, OpenAPI, Insomnia, HAR, <code>.http</code> or cURL.</p>
  </div></div>
</div>

<h2 class="pf-section">Documentation</h2>
<p class="pf-section-lead">Pick the guide that matches what you are doing.</p>

<div class="row g-3 mb-5">
  <div class="col-md-6 col-lg-4"><a class="pf-card" href="user-guide/index.md">
    <span class="pf-icon"><i class="bi bi-book"></i></span>
    <h3>User guide</h3>
    <p>Installing the app, workspaces, requests, auth, variables, responses, scripts, the runner, mocks, monitors, import, git and shortcuts.</p>
  </a></div>
  <div class="col-md-6 col-lg-4"><a class="pf-card" href="workspace-format/index.md">
    <span class="pf-icon"><i class="bi bi-file-earmark-code"></i></span>
    <h3>Workspace format</h3>
    <p>The on-disk layout, the JSON schema of every file, and what lives in <code>.postfree/</code>.</p>
  </a></div>
  <div class="col-md-6 col-lg-4"><a class="pf-card" href="server/index.md">
    <span class="pf-icon"><i class="bi bi-hdd-network"></i></span>
    <h3>Server</h3>
    <p>Deploying with Docker, administration, the git remote, realtime, hosted mocks and monitors, and the REST API.</p>
  </a></div>
  <div class="col-md-6 col-lg-4"><a class="pf-card" href="developer/index.md">
    <span class="pf-icon"><i class="bi bi-tools"></i></span>
    <h3>Developer guide</h3>
    <p>Architecture, building, testing, the performance harness, packaging and contribution conventions.</p>
  </a></div>
  <div class="col-md-6 col-lg-4"><a class="pf-card" href="api/index.md">
    <span class="pf-icon"><i class="bi bi-braces"></i></span>
    <h3>API reference</h3>
    <p>The public API of the <code>PostFree.Core</code> library.</p>
  </a></div>
  <div class="col-md-6 col-lg-4"><a class="pf-card" href="user-guide/keyboard-shortcuts.md">
    <span class="pf-icon"><i class="bi bi-keyboard"></i></span>
    <h3>Keyboard shortcuts</h3>
    <p>Every shortcut in the app, the cheat sheet and how to rebind keys.</p>
  </a></div>
</div>

<h2 class="pf-section">Quick start</h2>
<p class="pf-section-lead">From download to first response in a few minutes.</p>

<ol class="pf-steps">
  <li><a href="user-guide/install.md">Install the app</a> for your platform.</li>
  <li><a href="user-guide/workspaces.md">Create or open a workspace</a>: any folder becomes a git repo of JSON files.</li>
  <li><a href="user-guide/http-requests.md">Send your first request</a>, or <a href="user-guide/import-export.md">import</a> a Postman, Insomnia, OpenAPI or cURL source.</li>
  <li>To work with a team, <a href="server/deploy.md">deploy the server</a> and <a href="user-guide/collaboration.md">connect to it</a>.</li>
</ol>
