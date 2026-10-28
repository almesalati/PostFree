# Packaging and releasing

The desktop app ships as a Windows installer, a macOS app bundle in a disk image, and a Linux AppImage and tarball. The server ships as a Docker image. All desktop packages are self-contained: the .NET runtime is included, so users don't install .NET.

Every package script publishes `src/PostFree.Avalonia` in Release, which compiles ReadyToRun code (set in the project file) for a faster start. Build outputs go to `artifacts/` (gitignored).

## Versioning

The version is not stored in the repository. Each desktop script takes it as an argument and passes it to `dotnet publish` as `-p:Version=<version>`; without it the version is `1.0.0`.

| Package | How to set the version |
| --- | --- |
| Windows | `pwsh installer/build.ps1 -Version 1.2.3` |
| macOS | `packaging/macos/build-app.sh 1.2.3` |
| Linux | `packaging/linux/build-appimage.sh 1.2.3` |

## Windows installer

```shell
pwsh installer/build.ps1 -Version 1.2.3
```

Requires Inno Setup 6. The script looks for `iscc` on `PATH`, then in the default install folders, and stops with a hint (`winget install JRSoftware.InnoSetup`) if it isn't found.

Steps:

1. `dotnet publish` for `win-x64`, self-contained, ReadyToRun, English resources only, into `artifacts/publish/desktop`.
2. Compiles `installer/PostFree.iss` with that folder and the version.
3. Publishes the same app again as one self-contained file (native libraries included), into `artifacts/publish/single`.

Output, in `artifacts/installer/`:

| File | What it is |
| --- | --- |
| `PostFree-<version>-win-x64-setup.exe` | The installer. |
| `PostFree-<version>-win-x64.exe` | The portable app: one executable that runs without installing. On first start it extracts its native libraries to `%TEMP%\.net`, so that start is slower than the installed app's. |

What the installer does:

| Behaviour | Detail |
| --- | --- |
| Upgrades | The `AppId` in `PostFree.iss` is fixed and must never change: upgrades and uninstall find the existing installation by it. It is the AppId earlier PostFree desktop builds used, so installing over an existing PostFree installation upgrades it in place. |
| Stale executables | Deletes `PostFree.Desktop.exe` and `PostFree.Avalonia.exe` from earlier builds, so no outdated executable is left to start. Other files dropped between versions stay behind on upgrade. |
| Install scope | Per user by default, without a UAC prompt; the user can choose an all-users install in the dialog. |
| Requirements | 64-bit Windows 10 version 1809 (build 17763) or later. |
| Running app | Closes a running PostFree before replacing its files. |
| Shortcuts | A Start menu entry; a desktop icon is an unchecked option. Offers to launch the app at the end. |
| Uninstall | Leaves user data in place: the app data folder and every workspace with its `.postfree/` folder. |

The wizard images (`installer/wizard-*.bmp`) and the setup icon are produced by `art/render.ps1` (see [Icons](#icons)).

## macOS app and disk image

```shell
packaging/macos/build-app.sh 1.2.3 osx-arm64
```

Arguments: version (default `1.0.0`) and runtime identifier, `osx-arm64` (default) or `osx-x64`. Runs on macOS: it uses `iconutil`, `hdiutil` and, for signing, `codesign` and `xcrun`.

Steps:

1. Publishes self-contained for the runtime identifier.
2. Builds `artifacts/macos/PostFree.app`: the published files in `Contents/MacOS`, an `.icns` icon made from `art/png/`, and an `Info.plist` with bundle identifier `app.postfree`, the version, and a minimum macOS version of 12.0.
3. Creates `artifacts/macos/PostFree-<version>-<rid>.dmg`.

Signing and notarization run only when their environment variables are set:

| Variable | Effect |
| --- | --- |
| `SIGN_IDENTITY` | A "Developer ID Application: ..." identity. Signs the app with the hardened runtime and a timestamp, and signs the disk image. |
| `NOTARY_PROFILE` | A keychain profile created with `xcrun notarytool store-credentials`. With `SIGN_IDENTITY` also set, submits the disk image for notarization, waits, and staples the ticket. |

> [!WARNING]
> The script notes that it is untested on macOS. There is no entitlements file yet; if the hardened runtime rejects the app, one has to be added (for example allowing JIT).

## Linux AppImage and tarball

```shell
packaging/linux/build-appimage.sh 1.2.3
```

Argument: version (default `1.0.0`). Builds for `linux-x64`.

Steps:

1. Publishes self-contained into `artifacts/linux/PostFree.AppDir/usr/bin`.
2. Adds a `postfree.desktop` entry (category Development and Network), hicolor icons from 32 to 1024 px from `art/png/`, and an `AppRun` launcher.
3. Always writes `artifacts/linux/PostFree-<version>-linux-x64.tar.gz`: the same tree, which can be unpacked anywhere and started with `AppRun` or `usr/bin/PostFree`.
4. Writes `artifacts/linux/PostFree-<version>-x86_64.AppImage` if `appimagetool` is on `PATH` or `APPIMAGETOOL` points to it; otherwise it skips the AppImage with a message.

> [!WARNING]
> The script notes that it is untested on Linux.

## Server Docker image

Build from the repository root:

```shell
docker build -f docker/Dockerfile -t postfree-server .
```

The Dockerfile has three stages:

| Stage | Base | Does |
| --- | --- | --- |
| `git` | `mcr.microsoft.com/dotnet/aspnet:10.0` | Builds git from the kernel.org release tarball, after verifying its SHA-256 checksum, so the server's `git http-backend` is a known version rather than the distribution's. |
| `build` | `mcr.microsoft.com/dotnet/sdk:10.0` | Restores (in its own layer, from the project files only) and publishes `src/PostFree.Server` in Release. |
| `runtime` | `mcr.microsoft.com/dotnet/aspnet:10.0` | The published server plus the built git and its runtime libraries. A full glibc image, because git and LibGit2Sharp's native library need glibc. |

The git version is a build argument; the default is set in the Dockerfile:

```shell
docker build -f docker/Dockerfile --build-arg GIT_VERSION=2.55.0 -t postfree-server .
```

The runtime image runs as the non-root `app` user, listens on port 8080, keeps its data in the volumes `/data/repos`, `/data/keys` and `/data/mirrors`, and has a health check that calls `/health` every 30 seconds. `docker/compose.yaml` builds the same image as `postfree-server`. Configuration and deployment are covered in [Deploying the server](../server/deploy.md).

## Icons

`art/render.ps1` renders the logo (`src/PostFree.Desktop/Assets/Logo.xaml`) into every raster the build uses:

| Output | Used by |
| --- | --- |
| `src/PostFree.Desktop/Assets/PostFree.ico` (16 to 256 px) | The app executable's icon (also embedded as an app resource), and the installer's setup icon |
| `art/png/postfree-<size>.png` (32 to 1024 px) | The macOS and Linux packages, the documentation site |
| `installer/wizard-100.bmp`, `wizard-200.bmp`, `wizard-small-100.bmp`, `wizard-small-200.bmp` | The Inno Setup wizard, at 100% and 200% scale |

Run it after changing the logo. It needs Windows, because it uses the Windows presentation framework to render:

```shell
pwsh -STA -File art/render.ps1
```

`art/postfree.svg` is the vector logo used by the documentation site.
