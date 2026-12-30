---
name: releasing
description: Creates new Opal Companion releases by bumping versions, writing plain-language release notes in build.yaml, running tests, and tagging for GitHub Releases and Jellyfin's plugin catalogue. Use when preparing, cutting, tagging, or writing release notes for a release; do not use for regular feature or bug-fix commits.
---

# Releasing Opal Companion

Cutting a release updates version numbers, replaces `changelog` in `build.yaml`, verifies tests, and pushes a `vX.Y.Z` tag on `main`. Pushing that tag runs `.github/workflows/release.yml`, which publishes the GitHub Release and updates `manifest.json` on the `manifest` branch for Jellyfin's plugin catalogue.

## Release notes (`build.yaml` `changelog`)

Both the GitHub Release body and Jellyfin's plugin catalogue display `build.yaml`'s `changelog` verbatim to server owners and Opal users. Write it for them, not for developers.

- Describe the **user benefit** in plain, everyday UK English: what feels faster, works better, or is newly available in Opal or Jellyfin.
- Leave out technical internals: endpoint names, protocol versions, HTTP or ETag codes, class or field names, and caching or pagination mechanics.
- If there is no user-facing benefit worth highlighting (such as internal refactors, protocol groundwork, or minor fixes), write exactly: `Bug fixes and improvements.`
- Replace the previous release's `changelog` text; do not append to it.

### Examples

Good (user-facing improvements):

```yaml
changelog: >
  Faster browsing and syncing in Opal, including quicker detail pages, smoother
  playback startup, and up-to-date collections, playlists, and cast pages.
```

Good (no notable user-facing change):

```yaml
changelog: Bug fixes and improvements.
```

Bad (too technical for users):

```yaml
changelog: >
  Adds additive protocol v1 endpoints: single-round-trip Detail with ETag/304
  and inline MediaSegments/Trickplay, batch Hydrate, 64-bucket Reconcile,
  keyset-paginated Inventory, and lazy-cached VisualHints.
```

## Release workflow

1. Inspect changes since the latest tag (`git log <last-tag>..HEAD --oneline`) to choose the next `X.Y.Z` version and draft the `changelog`.
2. Update version strings so they match:
   - `build.yaml`: set `version` to `"X.Y.Z.0"` and replace `changelog`.
   - `Opal.Plugin/Opal.Plugin.csproj`: set `<Version>X.Y.Z</Version>`, `<AssemblyVersion>X.Y.Z.0</AssemblyVersion>`, and `<FileVersion>X.Y.Z.0</FileVersion>`.
   - `Opal.Plugin/PushNotificationService.cs`: update `OpalCompanion/X.Y.Z` in the `UserAgent` header.
3. Run `dotnet test Opal.Plugin.Tests` and verify all tests pass. Optionally run `scripts/package-plugin.sh` to confirm the zip packages cleanly without bundling Jellyfin assemblies.
4. Commit the release preparation on `main` (or merge it via pull request).
5. With the user's approval, push `main` and push the matching tag `vX.Y.Z`:

```sh
git tag vX.Y.Z
git push origin vX.Y.Z
```

## Gotchas

- **Tag and version must match**: `.github/workflows/release.yml` strips the fourth segment of `build.yaml`'s `version` (`1.4.0.0` → `v1.4.0`) and fails the workflow if the pushed tag does not match.
- **Do not edit the `manifest` branch manually**: the Release workflow updates `manifest.json` using `scripts/update-manifest.py` after building and testing the tagged commit.
- **Tagging publishes immediately**: pushing `vX.Y.Z` creates a public GitHub Release and offers the update to Jellyfin servers subscribed to the plugin repository.
