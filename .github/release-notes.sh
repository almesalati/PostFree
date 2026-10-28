#!/usr/bin/env bash
# Release description for a tag:  .github/release-notes.sh v1.2.0 > notes.md
# The tag's section of CHANGELOG.md (else the commits since the previous v* tag), then release-notes.md, then a compare link.
set -euo pipefail
tag="$1"
version="${tag#[vV]}"
root="$(cd "$(dirname "$0")/.." && pwd)"
repo="${GITHUB_REPOSITORY:-almesalati/PostFree}"
prev=$(git -C "$root" describe --tags --abbrev=0 --match 'v*' "$tag^" 2>/dev/null || true)

# Lines after "## [<version>]" up to the next "## [" heading or the link references.
section=$(awk -v h="## [$version]" 'index($0, h) == 1 { on = 1; next } on && (/^## \[/ || /^\[[^]]+\]: /) { exit } on' "$root/CHANGELOG.md")
if [ -n "$(echo "$section" | tr -d '[:space:]')" ]; then
  echo "$section"
else
  echo "## Changes"
  echo
  git -C "$root" log --no-merges --pretty='- %s (%h)' "${prev:+$prev..}$tag"
fi
sed "s/{version}/$version/g" "$root/.github/release-notes.md"
if [ -n "$prev" ]; then echo; echo "**Full changelog:** https://github.com/$repo/compare/$prev...$tag"; fi
