<img src="assets/icon.png" width="96" alt="Opal Companion icon">

# Opal Companion

**Faster library syncing and instant notifications for the Opal app.**

[![Build and test](https://github.com/applifted/opal-companion/actions/workflows/build.yml/badge.svg)](https://github.com/applifted/opal-companion/actions/workflows/build.yml)
[![Licence: GPL v3](https://img.shields.io/badge/licence-GPLv3-blue.svg)](LICENSE)

Opal Companion is an optional Jellyfin server plugin for Opal on Apple TV, iPhone and iPad. Opal keeps a local copy of your library so browsing is instant. With the plugin installed, Opal can ask Jellyfin for just what changed since its last sync, and load its Home screen in a single request, instead of re-reading the whole library. It can also send optional instant push notifications to iPhone and iPad when new episodes, movies or shows arrive.

Opal works without the plugin. If it isn't installed, or is disabled or out of date, Opal uses standard Jellyfin sync.

## Requirements

| Jellyfin | Opal Companion |
| --- | --- |
| 12.x | 1.x |
| 10.11 and earlier | Not supported; Opal uses standard sync |

There's nothing to configure in Jellyfin. The plugin doesn't transcode, run scheduled tasks or scan your library, and it only contacts Opal's push relay when a user enables instant notifications in Opal.

## Install from the plugin repository

1. In Jellyfin, open **Dashboard → Plugins** and add a plugin repository:
   - **Name:** Opal Companion
   - **URL:** `https://raw.githubusercontent.com/applifted/opal-companion/manifest/manifest.json`
2. Find **Opal Companion** in the plugin catalog and install it.
3. Restart Jellyfin.

Updates then appear in the catalog like any other plugin.

## Install manually

1. Download the latest `opal-companion_*.zip` from [Releases](https://github.com/applifted/opal-companion/releases).
2. Unzip it into a new `Opal Companion` folder inside Jellyfin's `plugins` folder. On most Linux installs that's `/var/lib/jellyfin/plugins`.
3. Restart Jellyfin.

## Privacy and security

- Every endpoint requires a signed-in Jellyfin user and only returns what that user can already see. API keys without a user are rejected.
- The plugin keeps a small change journal of item IDs and any active push registrations in Jellyfin's data folder. It stores no media, metadata copies or personal data.
- By default, nothing is sent outside your server. If a user opts in to instant notifications in Opal, the plugin sends only newly arrived item titles and IDs to Opal's fixed HTTPS push relay (`https://opal-push-relay.sajadxabedi.workers.dev`), filtered through that user's Jellyfin library access and parental rules.

To report a security issue, see [SECURITY.md](SECURITY.md).

## Uninstalling

Open **Dashboard → Plugins**, select **Opal Companion**, choose **Uninstall**, then restart Jellyfin. Opal switches back to standard sync on its own.

## Troubleshooting

- **The plugin shows as NotSupported.** It needs Jellyfin 12. Update Jellyfin, or uninstall the plugin; Opal works without it.
- **Opal doesn't seem faster.** Make sure Jellyfin was restarted after installing. Opal picks up the plugin on its next library refresh. The first sync after any Jellyfin restart is a full one by design.
- **Something else.** Check **Dashboard → Logs** for lines mentioning Opal, then [open an issue](https://github.com/applifted/opal-companion/issues/new/choose).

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
