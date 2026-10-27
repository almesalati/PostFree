# Workspaces and git

A server workspace is a bare git repository at `{Storage:ReposPath}/{workspaceId}.git` plus a row in the `Workspaces` table. The workspace files themselves (the format described in [Workspace format](../workspace-format/index.md)) only ever live in git; the server adds membership, branch ownership, pull requests and the git remote.

## Creating and deleting

`POST /workspaces` creates the bare repository first, then the database rows, and makes the creator the workspace's `Owner`. The repository is initialized with `http.receivepack` enabled and `HEAD` pointing at `refs/heads/main`, so clones check out `main` after the first push whatever git's default branch setting is. A new repository is empty until someone pushes.

Workspace names are required and at most 200 characters. Owners can rename a workspace (`PATCH /workspaces/{id}`); renaming doesn't touch the repository.

Deleting a workspace (`DELETE /workspaces/{id}` by an owner, or `DELETE /admin/workspaces/{id}` by an admin) removes the database row, its members, invites, mock settings, monitor runs, branches and pull requests, the bare repository and the mirror. Local clones are not affected.

## Roles

Each member has one role. Roles are ordered: `Viewer` < `Editor` < `Owner`.

| Capability | Viewer | Editor | Owner |
| --- | :---: | :---: | :---: |
| See the workspace, members, branches, pull requests and monitor runs | yes | yes | yes |
| Clone and pull over git | yes | yes | yes |
| Join realtime and see presence | yes | yes | yes |
| Comment on pull requests | yes | yes | yes |
| Leave the workspace | yes | yes | yes |
| Push branches; send live edits | | yes | yes |
| Open pull requests | | yes | yes |
| Manage hosted mock settings; run a monitor now | | yes | yes |
| Push to `main` while **Require pull requests** is on | | | yes |
| Own `main`: merge into it, close or reopen pull requests targeting it | | | yes |
| Push tags | | | yes |
| Rename or delete the workspace | | | yes |
| Change roles, remove other members | | | yes |
| Create, list and revoke invites | | | yes |
| Change workspace settings | | | yes |

Every workspace keeps at least one owner: the last owner can't be demoted, removed or leave. Callers who aren't members get 404 for the workspace and everything under it, so workspace ids don't leak.

## Invites

Owners create invite codes that grant a chosen role.

- A code is 128 random bits, encoded as 22 URL-safe base64 characters.
- It expires 7 days after creation.
- It can be redeemed once. Of two concurrent redeemers, only one succeeds.
- Redeeming (`POST /invites/{code}/redeem`) adds the caller as a member with the invite's role. An unknown code gives 404, an expired or used one 410, and an existing member 409.
- Only owners can list invites, since a code is a capability. The list includes redeemed invites with who redeemed them and when.
- Owners revoke unredeemed codes with `DELETE /workspaces/{id}/invites/{code}`.

Admins can also add members directly by email; see [Administration](administration.md).

## The git remote

### URL

```text
{server}/git/{workspaceId}.git
```

For example `https://postfree.example.com/git/0192f7a4-1c2e-7c3b-9a51-6f2d3e4b5a68.git`. The endpoint accepts GET and POST for any path below it and hands the request to `git http-backend`, so standard git smart-HTTP clients work.

### Authentication

Git uses HTTP Basic authentication:

- **Username**: anything; it is ignored. The app sends `postfree`.
- **Password**: a current access token from `/auth/login` or `/auth/refresh`.

The token is validated exactly as on the REST API, so it expires on the same schedule; clients refresh it through the API and retry. Missing or invalid credentials get 401 with `WWW-Authenticate: Basic realm="PostFree"`. A valid token from a non-member gets 404; a disabled account gets 403.

```bash
git clone "https://postfree:${ACCESS_TOKEN}@postfree.example.com/git/${WORKSPACE_ID}.git"
```

### Permissions on push

Viewers can't push at all (403). For Editors and Owners, the server reads the ref updates at the start of every push and checks each one before git sees the pack:

| Ref | Allowed |
| --- | --- |
| `refs/tags/*` | Owners only. |
| `main` | Owners always. Editors, unless the workspace's **Require pull requests** setting is on. Deleting `main` is never allowed. |
| Any other branch, new | Anyone who may push. The pusher becomes the branch's owner. |
| Any other branch, existing | Its owner only. A branch without a recorded owner belongs to the workspace's Owners. |
| Anything else | Refused: only branches and tags can be pushed. |

If any ref is refused, the whole push is refused, and each ref is reported back as `ng <ref> <reason>` so git shows the reason per ref. The reasons are:

- `only workspace owners can push tags`
- `only branches and tags can be pushed`
- `the default branch can't be deleted`
- `main is protected: push your own branch and open a pull request`
- `this branch belongs to someone else: push your own branch and open a pull request`
- `rejected with the rest of the push` (for the other refs of a refused push)

History of `main` and tags is append-only: when a push touches `main`, a tag or any non-branch ref, git is run with `receive.denyNonFastForwards`, so it refuses force-pushes there. Owners of other branches may rewrite their own branches, but not in the same push as an update to `main`.

Pushes of one workspace are serialized with each other and with pull request merges and branch deletes, so ownership checks and ref updates never interleave.

### After a push

When a push succeeds, the server:

1. records the pusher as owner of every pushed branch that now exists without an owner, and drops the owner rows of branches that were deleted;
2. sends `BranchesChanged` to the workspace's realtime group, and `Pushed` with the new tip for each branch the push moved or created (see [Realtime](realtime.md));
3. refreshes the workspace mirror in the background.

There is no request size limit for git requests on the server side, and gzip-compressed request bodies are accepted.

## Branches

A branch belongs to whoever pushed it first. Only its owner moves or deletes it. `main` belongs to the workspace's Owners.

| Endpoint | Who | Notes |
| --- | --- | --- |
| `GET /workspaces/{id}/branches` | Members | Branches with owner, `isDefault` and creation time; `main` first, then by name. |
| `DELETE /workspaces/{id}/branches?name={branch}` | The branch's owner | Deletes the branch from the server repository and its owner row. `main` can't be deleted. |
| `GET /workspaces/{id}/settings` | Members | `{ "requirePullRequests": false }` |
| `PUT /workspaces/{id}/settings` | Owners | Turns **Require pull requests** on or off. |

With **Require pull requests** on, Editors reach `main` only through pull requests, which the workspace's Owners merge.

## Pull requests

Pull requests live in the database and refer to branches of the server repository. Numbers are per workspace, starting at 1.

| Action | Who |
| --- | --- |
| Open | Editors and Owners. Both branches must already be on the server and must differ. |
| Edit title or description | The author. |
| Close or reopen | The author, or the owner of the target branch. |
| Comment | Any member. |
| Merge | The owner of the target branch only (for `main`, the workspace's Owners). |

Rules:

- Titles are required and at most 200 characters; descriptions at most 20,000; comments at most 10,000.
- At most one open pull request per source and target branch pair.
- A merged pull request can't be closed or reopened, and the state can't be set to `Merged` directly.

### Merging

`POST /workspaces/{id}/pulls/{number}/merge` merges inside the bare repository, with the merging user as the commit author:

| Strategy | Result | Commit message |
| --- | --- | --- |
| `MergeCommit` (default) | Always a merge commit, even when a fast-forward was possible. | `Merge pull request #{n} from {source}` followed by a blank line and the title. |
| `Squash` | One commit on the target with the merged tree. | `{title} (#{n})` |

If the branches conflict, nothing is written and the server answers 409 with the conflicting paths (`conflicts`). With `deleteSourceBranch: true`, the source branch is deleted after the merge when the merging user owns it and it isn't `main`.

A merge moves the target branch like a push: the server sends `Pushed` for the target, `BranchesChanged`, and refreshes the mirror if the target is `main`. Every change to a pull request (created, edited, commented, merged, closed, reopened) sends `PullRequestChanged` with the full pull request.

The app's side of this is described in [Pull requests](../user-guide/pull-requests.md).

## Mirrors

Hosted mocks, monitors and the admin statistics need to read workspace files, which a bare repository doesn't have. The server keeps one ordinary working copy per workspace at `{Storage:MirrorsPath}/{workspaceId}`:

- It is created on first use by initializing a repository with the bare repository as `origin` (this also works while the bare repository is still empty).
- Each read compares the cached commit with the tip of `main` in the bare repository. If they differ, the mirror fetches, hard-resets to `origin/main`, removes untracked files and reloads the workspace.
- The loaded workspace is cached per commit, so repeated reads of an unchanged workspace cost one ref lookup.
- Pushes and merges into `main` warm the mirror in the background; readers never see a stale copy because they always compare against the bare tip.
- If the mirror directory is missing or not a valid repository, it is rebuilt.
- It is deleted with the workspace.

Only `main` is mirrored: hosted mocks and monitors always see what is on `main`. Until a `workspace.json` has been pushed to `main`, the mirror has no workspace.
