# Contributing to PostFree

Thanks for helping. Bug reports, ideas and pull requests are all welcome.

## Before you start

- **Bugs and ideas:** open an issue with the bug or feature form. For a larger change, open an issue first so we can agree on the approach before you spend time on it.
- **Security problems:** don't open a public issue. See [SECURITY.md](SECURITY.md).
- Everyone taking part follows the [Code of Conduct](CODE_OF_CONDUCT.md).

## Build and run

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download). Docker is only needed for the server and its tests.

```shell
dotnet build PostFree.slnx                         # warnings are errors
dotnet run --project src/PostFree.Avalonia         # the desktop app (add --perf for timings)
dotnet test --project tests/PostFree.Core.Tests    # also PostFree.Avalonia.Tests, and PostFree.Server.Tests (needs Docker)
docker compose -f docker/compose.yaml up -d --build  # the collaboration server
```

The [developer guide](docs/site/developer/index.md) covers the architecture, [building](docs/site/developer/building.md), [testing](docs/site/developer/testing.md), [performance](docs/site/developer/performance.md) and [packaging](docs/site/developer/packaging.md).

## Making a change

The rules every change follows are in [Contributing](docs/site/developer/contributing.md). The short version:

- Desktop work goes in `src/PostFree.Avalonia` (and the view-models it links from `src/PostFree.Desktop/ViewModels`). The rest of `src/PostFree.Desktop` is the retired WPF app; leave it alone.
- Performance is a requirement: never block the UI thread, and bring before/after numbers (`--perf` or the benchmarks) for changes to hot paths.
- `src/PostFree.Core` is a library: `ConfigureAwait(false)` on every `await`.
- Workspace files are written only through `WorkspaceStore`; secrets and local state never leave `.postfree/` or the app data folder.
- Use the design-system keys in `src/PostFree.Avalonia/Themes`, and register new shortcuts in `src/PostFree.Desktop/Shortcuts`.
- Add or update tests: one focused test file per feature.
- Add a line under `## [Unreleased]` in [CHANGELOG.md](CHANGELOG.md) for anything a user would notice.
- After adding, removing or upgrading a package, run `pwsh packaging/third-party-notices.ps1` and commit the regenerated `THIRD-PARTY-NOTICES.txt`.

## Pull requests

- Keep a pull request to one focused change, and describe what it changes and why.
- CI builds the projects your change affects; it doesn't run the tests, so run the tests for what you changed before opening the pull request.
- Commit messages are plain and descriptive.

## License

PostFree is MIT-licensed. By contributing, you agree that your contributions are licensed under the [MIT License](LICENSE).
