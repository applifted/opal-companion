# Opal Jellyfin Companion

**Faster library syncing for Opal.**

Browse locally on Apple TV, iPhone and iPad, with resumable library updates from Jellyfin.

Optional companion for Opal on Apple TV, iPhone and iPad. Targets **Jellyfin 12.x / .NET 10**. Earlier Jellyfin versions continue to work with Opal's standard sync.

## Build and install

```sh
dotnet build Opal.Plugin -c Release
dotnet test Opal.Plugin.Tests
```

Copy `Opal.Plugin/bin/Release/net10.0/Opal.Plugin.dll` into an `Opal` directory under Jellyfin's plugin directory and restart Jellyfin. Do not copy Jellyfin's dependency assemblies. No configuration, credentials or client setup is needed. Removing the plugin restores standard sync automatically.

Upgrading from a build named Chroma: delete the old `Chroma` plugin directory before adding `Opal`. The plugin ID is unchanged, so Jellyfin treats it as the same plugin; two copies must not be installed at once. Endpoints moved from `/Chroma` to `/Opal`, so app builds from before the rename fall back to standard sync until updated.

The protocol and Opal integration are described in [docs/protocol.md](docs/protocol.md).
