<img src="assets/icon.png" width="96" alt="Opal Companion icon">

# Opal Companion

**Faster library syncing for the Opal app.**

[![Build and test](https://github.com/applifted/opal-jellyfin-plugin/actions/workflows/build.yml/badge.svg)](https://github.com/applifted/opal-jellyfin-plugin/actions/workflows/build.yml)
[![Licence: GPL v3](https://img.shields.io/badge/licence-GPLv3-blue.svg)](LICENSE)

Opal Companion is an optional Jellyfin server plugin for Opal on Apple TV, iPhone and iPad. Opal keeps a local copy of your library so browsing is instant. With the plugin installed, Opal can ask Jellyfin for just what changed since its last sync, and load its Home screen in a single request, instead of re-reading the whole library.

Opal works without the plugin. If it isn't installed, or is disabled or out of date, Opal uses standard Jellyfin sync.

## Requirements

| Jellyfin | Opal Companion |
| --- | --- |
| 12.x | 1.x |
| 10.11 and earlier | Not supported; Opal uses standard sync |

There's nothing to configure. The plugin doesn't transcode, run scheduled tasks or scan your library, and it doesn't connect to anything outside your server.

## Install from the plugin repository

1. In Jellyfin, open **Dashboard → Plugins** and add a plugin repository:
   - **Name:** Opal
   - **URL:** `https://raw.githubusercontent.com/applifted/opal-jellyfin-plugin/manifest/manifest.json`
2. Find **Opal Companion** in the plugin catalog and install it.
3. Restart Jellyfin.

Updates then appear in the catalog like any other plugin.

## Install manually

1. Download the latest `opal-companion_*.zip` from [Releases](https://github.com/applifted/opal-jellyfin-plugin/releases).
2. Unzip it into a new `Opal Companion` folder inside Jellyfin's `plugins` folder. On most Linux installs that's `/var/lib/jellyfin/plugins`.
3. Restart Jellyfin.

### Upgrading from Chroma Companion

Early test builds were called Chroma Companion. Delete the old `Chroma` plugin folder before installing Opal Companion, then restart Jellyfin. The plugin ID is the same, so the two must never be installed together.

## Privacy and security

- Every endpoint requires a signed-in Jellyfin user and only returns what that user can already see. API keys without a user are rejected.
- The plugin keeps a small change journal of item IDs in Jellyfin's data folder. It stores no media, metadata copies or personal data.
- Nothing is sent outside your server.

To report a security issue, see [SECURITY.md](SECURITY.md).

## Uninstalling

Open **Dashboard → Plugins**, select **Opal Companion**, choose **Uninstall**, then restart Jellyfin. Opal switches back to standard sync on its own.

## Troubleshooting

- **The plugin shows as NotSupported.** It needs Jellyfin 12. Update Jellyfin, or uninstall the plugin; Opal works without it.
- **Opal doesn't seem faster.** Make sure Jellyfin was restarted after installing. Opal picks up the plugin on its next library refresh. The first sync after any Jellyfin restart is a full one by design.
- **Something else.** Check **Dashboard → Logs** for lines mentioning Opal, then [open an issue](https://github.com/applifted/opal-jellyfin-plugin/issues/new/choose).

## Building from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```sh
dotnet build Opal.Plugin -c Release
dotnet test Opal.Plugin.Tests
```

`scripts/package-plugin.sh` builds the installable zip in `dist/` (it also needs Python 3 with PyYAML, and `zip`). See [CONTRIBUTING.md](CONTRIBUTING.md) for how releases work, and [docs/protocol.md](docs/protocol.md) for the API Opal uses.

## Licence

Copyright © 2026 Applifted. Opal Companion is free software under the [GNU General Public License v3](LICENSE).

The Opal name and logo are not covered by the code licence. Opal Companion is not affiliated with or endorsed by the Jellyfin project.
