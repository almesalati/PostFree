# Install

PostFree ships as a self-contained desktop app: the .NET runtime is bundled, so nothing else needs to be installed first. Packages are built for Windows (x64), macOS (Apple silicon or Intel) and Linux (x64).

To build the packages or run the app from source, see [Building](../developer/building.md) and [Packaging](../developer/packaging.md).

## Windows

The Windows installer is `PostFree-<version>-win-x64-setup.exe`.

| Item | Details |
| --- | --- |
| Requirements | Windows 10 version 1809 or later, x64. |
| Install scope | Per user by default, with no administrator prompt. The installer's dialog lets you choose an install for all users instead. |
| Default folder | `PostFree` under your per-user programs folder (or under Program Files for an all-users install). |
| Shortcuts | A Start menu entry. A desktop icon is optional (off by default). |
| Running app | The installer closes a running PostFree before it replaces files. |
| After install | It offers to start PostFree. |

Running a newer installer over an existing install upgrades it in place. Executables left by earlier builds (`PostFree.Desktop.exe`, `PostFree.Avalonia.exe`) are removed, so only `PostFree.exe` remains.

### Uninstall

Uninstall from Windows Settings (Apps) like any other app. Uninstalling removes the program files only: your settings folder and your workspace folders, including their `.postfree` local state, are left in place.

## macOS

The macOS package is a disk image, `PostFree-<version>-<rid>.dmg`, where `<rid>` is `osx-arm64` (Apple silicon) or `osx-x64` (Intel). It contains `PostFree.app`. Open the disk image and copy `PostFree.app` to your Applications folder.

| Item | Details |
| --- | --- |
| Requirements | macOS 12 or later. |
| Bundle | `PostFree.app`, bundle identifier `app.postfree`. |
| Signing | The app and disk image are code-signed and notarized only when the package was built with signing credentials. |

To uninstall, delete `PostFree.app`. Your settings folder and workspaces stay.

On macOS the menu bar commands are in the system menu bar, and Preferences is in the application menu.

## Linux

Linux packages come in two forms:

| Package | How to run it |
|---|---|
| `PostFree-<version>-x86_64.AppImage` | Make it executable (`chmod +x`) and run it. |
| `PostFree-<version>-linux-x64.tar.gz` | Unpack it anywhere and run `AppRun` (or `usr/bin/PostFree`) from the unpacked folder. The tarball also contains a `postfree.desktop` entry and icons under `usr/share`. |

To uninstall, delete the AppImage or the unpacked folder.

> [!NOTE]
> The macOS and Linux packaging scripts are marked in the repository as not yet tested on those platforms.

## Secret storage

Secret environment values and your server sign-in are encrypted with the operating system's keyring:

| OS | Keyring |
|---|---|
| Windows | DPAPI, scoped to your Windows user. |
| macOS | The login Keychain, through the `security` tool, under the service name `PostFree`. |
| Linux | libsecret, through the `secret-tool` command, under the service name `PostFree`. |

On Linux, install the package that provides `secret-tool` if you want to save secret values. Without a keyring PostFree refuses to save secrets rather than writing them in plain text. See [Variables and environments](variables.md#secrets).

## Where PostFree keeps its files

PostFree keeps two kinds of local data.

**App settings** live in a per-user folder named `PostFree` inside the system's application data folder (on Windows, `%APPDATA%\PostFree`). Up to version 0.8.0 the folder was named `PostFree.Avalonia`; PostFree renames it on the first start after the update, so your settings carry over. **Preferences > Data > Settings folder** shows the exact path and has an **Open folder** button.

| File | Contents |
|---|---|
| `settings.json` | Preferences, theme, density, recent workspaces, window position, sidebar section sizes and other app-wide settings. |
| `layout.json` | The dock layout of tool windows. |
| `session.bin` | Your server sign-in (refresh token and profile), protected with the keyring. |
| `perf.log` | Timing log, written only when started with `--perf`. |
| `plugins/` | Installed [plugins](plugins.md) and their private data. |
| `plugins-dev/` | Only if you have used `--plugin-dev`: copies of build folders, removed at a later start, and development plugins' data. |

**Workspace data** lives in the workspace folder you chose. Shared files (collections, environments, monitors, `workspace.json`) are committed to git. Local-only state (current variable values, secrets, cookies, open tabs and drafts, response history) is in the workspace's `.postfree` folder, which is git-ignored. See [Workspace format](../workspace-format/index.md) and [Local state](../workspace-format/local-state.md).

## Command-line options

```text
PostFree [workspace-folder] [--perf] [--no-plugins] [--plugin-dev <folder>]
```

| Argument | Effect |
|---|---|
| `workspace-folder` | Opens this workspace at startup instead of the most recent one. The folder must contain a `workspace.json`; if it doesn't, PostFree falls back to the most recent workspace that still exists. |
| `--perf` | Writes startup and interaction timings to `perf.log` in the settings folder and logs every UI-thread stall over 200 ms. See [Performance](../developer/performance.md). |
| `--no-plugins` | Safe mode: plugins stay installed and none of them runs in this session. See [Plugins](plugins.md#safe-mode). |
| `--plugin-dev <folder>` | For plugin authors: runs a plugin from its build folder for this session, with no install prompt. Repeatable. `--no-plugins` wins over it. See [Writing plugins](../developer/writing-plugins.md#run-it-from-its-build-folder). |

Environment variables:

| Variable | Effect |
|---|---|
| `POSTFREE_APPDATA` | Use this folder instead of the default settings folder (for side-by-side runs or tests). |
| `POSTFREE_PERF_LOG` | Write the `--perf` log to this file instead. |

At startup PostFree reopens the most recent workspace that still exists, unless a workspace folder was given on the command line or Preferences > General > Reopen the last workspace at startup is off.
