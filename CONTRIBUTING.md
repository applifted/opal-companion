# Contributing

Thanks for helping improve Opal Companion.

## Before you start

- For bugs, [open an issue](https://github.com/applifted/opal-jellyfin-plugin/issues/new/choose) with your Jellyfin and plugin versions.
- For new features or larger changes, open an issue first so we can agree on the approach. Opal's client depends on the protocol in [docs/protocol.md](docs/protocol.md), so changes there need care.
- Report security issues privately, as described in [SECURITY.md](SECURITY.md).

## Development

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```sh
dotnet build Opal.Plugin -c Release
dotnet test Opal.Plugin.Tests
scripts/package-plugin.sh   # optional: builds the installable zip (needs Python 3 with PyYAML, and zip)
```

The plugin builds against Jellyfin 12.0 so it loads on every 12.x server. Tests use fixtures and mocks; never point them at a real Jellyfin server.

## Pull requests

- Branch from `main` and keep each pull request to one change.
- Add or update tests for behaviour changes.
- Keep the endpoints backwards compatible, or bump the protocol version in `docs/protocol.md`.
- Use UK English in documentation and user-facing text.
- The build and tests must pass on GitHub before merging.

By contributing, you agree that your contributions are licensed under the [GNU General Public License v3](LICENSE).

## Releases

For maintainers:

1. In `build.yaml`, bump `version` (four parts, for example `1.1.0.0`) and replace `changelog` with this release's notes.
2. Merge that change into `main`.
3. Tag the merge commit with the version's first three parts and push the tag:

   ```sh
   git tag v1.1.0
   git push origin v1.1.0
   ```

The **Release** workflow builds and tests the plugin, publishes a GitHub Release with the zip, and adds the version to `manifest.json` on the `manifest` branch. Jellyfin servers that use the plugin repository see the update in their catalog.

To change the plugin artwork, update `assets/source/opal-mark.png` and run `scripts/render-artwork.sh` (needs ImageMagick and the Inter Display font).
