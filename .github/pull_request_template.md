<!-- Security fix? Don't open a public pull request: report it privately first, see SECURITY.md. -->

## What and why

<!-- One focused change: what it does, and why. Link the issue it fixes: "Fixes #123". Larger changes need an agreed issue first. -->

## How it was tested

<!-- The test commands you ran and their result, and what you tried by hand (on which OS). UI changes: before/after screenshots, light and dark. -->

## Risk

<!-- Say so if this touches any of these, and how: sign-in, tokens or secrets; workspace file format; database migrations; scripts or imports of untrusted files; workflows or packaging. Otherwise "None". -->

## Checklist

<!-- Tick what you did; write "n/a" next to what doesn't apply. -->

- [ ] `dotnet build PostFree.slnx` passes with no warnings
- [ ] Tests added or updated, and the tests for what I changed pass locally (CI doesn't run them)
- [ ] No secrets, private data or local state (`.postfree/`, `artifacts/`) in the diff, the test data or the screenshots
- [ ] Nothing blocks the UI thread; hot paths have before/after numbers from `--perf` or the benchmarks
- [ ] `CHANGELOG.md`: a line under `## [Unreleased]` for user-visible changes, and the docs updated
- [ ] Packages changed: `THIRD-PARTY-NOTICES.txt` regenerated with `pwsh packaging/third-party-notices.ps1`
- [ ] Code I didn't write is named above with its source and license, and the license is compatible with MIT
