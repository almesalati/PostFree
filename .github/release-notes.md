
## Downloads

| Platform | File | Notes |
|---|---|---|
| Windows x64 | `PostFree-{version}-win-x64-setup.exe` | Installer. |
| Windows x64 | `PostFree-{version}-win-x64.exe` | Portable single file; the first launch is slower while it unpacks. |
| macOS (Apple Silicon) | `PostFree-{version}-osx-arm64.dmg` / `.zip` | Not notarized: the first time, right-click PostFree.app → **Open**. |
| Linux x64 | `PostFree-{version}-x86_64.AppImage` | `chmod +x` and run. |
| Linux x64 | `PostFree-{version}-linux-x64.tar.gz` | Unpack anywhere and run `AppRun`. |

The builds are self-contained: no .NET install needed. On Linux, install the X11 session libraries if they are missing (`sudo apt install libice6 libsm6`). Windows SmartScreen may warn because the builds aren't code-signed yet.

The collaboration server runs in Docker: `docker compose -f docker/compose.yaml up -d --build` (see [Run the collaboration server](https://github.com/almesalati/PostFree#run-the-collaboration-server)).
