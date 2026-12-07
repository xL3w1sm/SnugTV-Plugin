# SnugTV plugin for Jellyfin

The companion plugin for the SnugTV app. It adds houses, profiles, email invites, sign-in codes and optional Seerr and TMDB support to your own Jellyfin server.

## Install

1. In Jellyfin, open **Dashboard > Plugins > Repositories** and add this repository:

   ```
   https://raw.githubusercontent.com/xL3w1sm/SnugTV-Plugin/main/manifest.json
   ```

2. Open **Catalog**, find **SnugTV** and click **Install**.
3. Restart Jellyfin.
4. Set it up under **Dashboard > Plugins > SnugTV**.
5. Turn on **Quick Connect** (Dashboard > General).

Needs Jellyfin 12.4 or newer.

## Source and licence

The plugin's source code is in [`src/`](src/), released under the GPL 3.0 (see [LICENSE](LICENSE)), like Jellyfin's own plugins. The SnugTV app itself is not part of this repository.

To build it: `dotnet build src/Jellyfin.Plugin.SnugTV -c Release` (needs the .NET 10 SDK).
