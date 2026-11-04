# Deploy

The server ships as a Docker image built from `docker/Dockerfile`, and `docker/compose.yaml` runs it next to PostgreSQL. Both files live in the repository; build from the repository root.

## Quick start

```bash
docker compose -f docker/compose.yaml up -d --build
```

This starts two services in the compose project `postfree`:

| Service | Image | Notes |
| --- | --- | --- |
| `postgres` | `postgres:17` | Database `postfree`, user `postfree`. Health-checked with `pg_isready` every 5 seconds. |
| `server` | `postfree-server` (built locally) | Listens on port 8080, published as `8080:8080`. Starts once `postgres` is healthy. |

Both restart `unless-stopped`. The server is then reachable at `http://localhost:8080`; that is also the default server address in the app's sign-in dialog.

Without an admin configured, anyone who can reach the server can register. To start with an admin account instead, set the admin settings described below before the first start.

## The image

`docker/Dockerfile` has three stages:

1. **git**: builds git from the kernel.org release tarball (checksum verified against `sha256sums.asc`) into `/opt/git`, without Tcl/Tk, gettext, Perl, Python or Rust.
2. **build**: restores and publishes `PostFree.Server` in Release with the .NET 10 SDK.
3. **runtime**: `mcr.microsoft.com/dotnet/aspnet:10.0` plus git's runtime libraries and `curl`. It copies `/opt/git` and the published app, creates `/data/repos`, `/data/keys` and `/data/mirrors` owned by the `app` user, and runs as `app`.

The runtime image declares `VOLUME ["/data/repos", "/data/keys", "/data/mirrors"]`, exposes port 8080 and has a Docker health check that calls `curl -fsS http://localhost:8080/health` every 30 seconds (timeout 5 s, start period 20 s, 3 retries).

The `.dockerignore` at the repository root is an allow-list: only `Directory.Build.props`, `Directory.Packages.props`, `src/PostFree.Core/` and `src/PostFree.Server/` go into the build context.

### Choosing the git version

The `GIT_VERSION` build argument picks the git release bundled for `git http-backend`. The Dockerfile default is `2.56.0`.

```bash
# With compose
GIT_VERSION=2.55.0 docker compose -f docker/compose.yaml build

# Plain docker
docker build -f docker/Dockerfile --build-arg GIT_VERSION=2.55.0 -t postfree-server .
```

## Configuration

The server reads standard ASP.NET Core configuration: `appsettings.json`, then environment variables. In environment variables, `:` becomes `__` (for example `Storage:ReposPath` is `Storage__ReposPath`).

### Server settings

| Key | Environment variable | Default | Purpose |
| --- | --- | --- | --- |
| `ConnectionStrings:Postgres` | `ConnectionStrings__Postgres` | empty in `appsettings.json` | Npgsql connection string. Compose sets `Host=postgres;Database=postfree;Username=postfree;Password=${POSTGRES_PASSWORD:-postfree}`. |
| `Storage:ReposPath` | `Storage__ReposPath` | `/data/repos` | Root of the bare repositories (`{ReposPath}/{workspaceId}.git`). Required; validated at startup. |
| `Storage:KeysPath` | `Storage__KeysPath` | `/data/keys` | Data Protection key ring. Required; the server refuses to start without it. |
| `Storage:MirrorsPath` | `Storage__MirrorsPath` | `/data/mirrors` | Working copies used by hosted mocks and monitors (`{MirrorsPath}/{workspaceId}`). |
| `Git:Executable` | `Git__Executable` | `git` (`/opt/git/bin/git` in the image) | The git binary that runs `http-backend`. |
| `Git:GcTimeoutSeconds` | `Git__GcTimeoutSeconds` | `300` | Longest an admin's **Run git gc** may take (5 to 3600). |
| `Admin:Email` | `Admin__Email` | not set | Email of the root admin, provisioned at startup. |
| `Admin:Password` | `Admin__Password` | not set | Password used to create the root admin account (required when that account doesn't exist yet). |
| `Admin:ResetPassword` | `Admin__ResetPassword` | not set (off) | `true` resets the admin's password to `Admin:Password` and unlocks the account on every start. For lockout recovery only. |
| `Logging:LogLevel:*` | `Logging__LogLevel__*` | `Default` Information; `Microsoft.AspNetCore` and `Microsoft.EntityFrameworkCore.Database.Command` Warning | Log levels. |
| `Logs:Capacity` | `Logs__Capacity` | `5000` | Log entries kept in memory for the admin **Logs** section (100 to 1,000,000). |
| `AllowedHosts` | `AllowedHosts` | `*` | Host filtering. |

How the `Admin:*` settings behave is described in [Administration](administration.md#the-first-admin).

The Dockerfile also sets:

| Environment variable | Value | Purpose |
| --- | --- | --- |
| `ASPNETCORE_HTTP_PORTS` | `8080` | Kestrel listens on plain HTTP port 8080. |
| `Storage__ReposPath`, `Storage__KeysPath`, `Storage__MirrorsPath` | `/data/repos`, `/data/keys`, `/data/mirrors` | The volume paths. |
| `Git__Executable` | `/opt/git/bin/git` | The bundled git. |
| `PATH` | `/opt/git/bin:$PATH` | Puts the bundled git first. |

`ASPNETCORE_ENVIRONMENT=Development` additionally loads `appsettings.Development.json` (a local PostgreSQL on `localhost:5432` and storage under `docker/data/`) and serves the OpenAPI document at `/openapi/v1.json`. Production deployments should leave it unset.

### Compose variables

`docker/compose.yaml` substitutes these variables when compose runs:

| Variable | Default | Used for |
| --- | --- | --- |
| `POSTGRES_PASSWORD` | `postfree` | Password of the `postfree` database user, used by both services. Change it for any real deployment. |
| `POSTFREE_ADMIN_PASSWORD` | none | Referenced by the commented-out `Admin__Password` line; compose refuses to start if that line is enabled and the variable is unset. |
| `GIT_VERSION` | Dockerfile default | Build argument, see above. |

To configure an admin, uncomment the admin lines in the `server` service:

```yaml
    environment:
      ConnectionStrings__Postgres: Host=postgres;Database=postfree;Username=postfree;Password=${POSTGRES_PASSWORD:-postfree}
      Storage__MirrorsPath: /data/mirrors
      Admin__Email: admin@example.com
      Admin__Password: ${POSTFREE_ADMIN_PASSWORD:?set POSTFREE_ADMIN_PASSWORD}
```

### Volumes

| Volume | Mount | Contents |
| --- | --- | --- |
| `pgdata` | `/var/lib/postgresql/data` (postgres) | The database. |
| `repos` | `/data/repos` | Bare git repositories: the workspace content. |
| `keys` | `/data/keys` | Data Protection keys. Without them, every issued access and refresh token is invalid. |
| `mirrors` | `/data/mirrors` | Working copies for mocks and monitors; rebuilt from `repos` if lost. |

## TLS and reverse proxy

The container speaks plain HTTP. For anything beyond localhost, put a TLS-terminating reverse proxy in front of it. The proxy must:

- send `X-Forwarded-For`, `X-Forwarded-Proto` and `X-Forwarded-Host`. The server applies all three.
- forward WebSocket upgrade requests on `/hubs/` so realtime connections can use WebSockets.
- allow large request bodies on `/git/`. The server removes Kestrel's request size limit for git requests so big pushes work; any limit in the proxy still applies.

> [!WARNING]
> The server accepts forwarded headers from any address, because the proxy's container address isn't known in advance. Keep port 8080 reachable only from the proxy, not from untrusted networks.

Apps then use the proxy's `https://` address as the server URL. Git clones use the same address (`https://host/git/{workspaceId}.git`).

## Data protection keys

Access and refresh tokens are encrypted with ASP.NET Core Data Protection under the application name `PostFree`, with the key ring stored in `Storage:KeysPath`. Keep that directory on a persistent volume: if it is lost or replaced, every outstanding token becomes invalid and users must sign in again. Git credentials are access tokens too, so the same applies to git sync.

## Startup

On every start the server:

1. Validates the storage settings (`ReposPath` and `KeysPath` are required).
2. Applies any pending EF Core migrations to the database.
3. Creates the `Admin` role if missing, creates the settings row on the first start that has the settings table, and provisions the admin from `Admin:*` if configured.
4. Starts the monitor scheduler, which runs its first check immediately and then every 30 seconds.

If admin provisioning fails (for example `Admin:Password` doesn't meet the password rules), startup fails with a message starting `Admin bootstrap failed.`

During shutdown the server answers new requests to `/hubs` with 503; apps reconnect on their own schedule once it is back.

## Upgrading

Rebuild and restart:

```bash
docker compose -f docker/compose.yaml up -d --build
```

Database migrations are applied automatically when the new server starts. Volumes are kept, so repositories, keys and the database carry over.

## Tearing down

```bash
# Stop and remove the containers, keep the data
docker compose -f docker/compose.yaml down

# Stop and delete everything, including all volumes (database, repositories, keys)
docker compose -f docker/compose.yaml down -v
```

> [!CAUTION]
> `down -v` deletes every workspace repository, account and key on the server. Local copies in the apps stay on disk.

## Backups

Back up the `pgdata`, `repos` and `keys` volumes, together. The database holds accounts, membership and pull requests; the `repos` volume holds the workspace content; the `keys` volume keeps existing sessions valid after a restore. The `mirrors` volume needs no backup.

## Running without Docker

The server also runs with `dotnet run --project src/PostFree.Server`. It then needs a reachable PostgreSQL, a git binary on `PATH` (or `Git:Executable`), and the storage settings. In the Development environment, `appsettings.Development.json` points at `Host=localhost;Port=5432;Database=postfree;Username=postfree;Password=postfree` and stores data under `docker/data/`, and the launch profile listens on `https://localhost:30938` and `http://localhost:30939`. See [Building](../developer/building.md).
