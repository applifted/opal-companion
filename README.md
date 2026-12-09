<img src="assets/icon.png" width="96" alt="Opal Companion icon">

# Opal Companion

Opal Companion is an optional Jellyfin plugin for Opal on Apple TV, iPhone and iPad.

- Get notified when new media is available in your library.
- See library changes sooner with faster syncing.

On routine syncs, Opal picks up additions, edits and removals for movies, shows, seasons and episodes, along with changes to your watched status, playback progress and favourites.

## Installation

Opal Companion requires Jellyfin 12.x. Opal uses standard Jellyfin sync without the plugin.

1. In the Jellyfin Dashboard, open **Plugins → Repositories** and add a repository named **Opal Companion** with this URL:

   ```text
   https://raw.githubusercontent.com/applifted/opal-companion/manifest/manifest.json
   ```

2. Open the plugin catalogue, select **Opal Companion** and click **Install**.
3. After installing Opal Companion, go to the **Jellyfin Dashboard** and click **Restart**.

### Manual installation

1. Download the latest `opal-companion_*.zip` from [Releases](https://github.com/applifted/opal-companion/releases).
2. Extract the ZIP into a new folder named `Opal Companion` inside Jellyfin’s `plugins` folder (usually `/var/lib/jellyfin/plugins` on Linux).
3. After installing Opal Companion, go to the **Jellyfin Dashboard** and click **Restart**.

## Privacy

If you turn on notifications in Opal, Cloudflare sends them to your iPhone or iPad. You only receive alerts for titles your Jellyfin account can access.

## Licence

Copyright © 2026 Applifted. Opal Companion is free software under the [GNU General Public License v3](LICENSE).

The Opal name and logo are not covered by the code licence. Opal Companion is not affiliated with or endorsed by the Jellyfin project.
