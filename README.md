# Jellyfin Theme Songs Plugin

This fork of [SalGnt’s Theme Songs plugin](https://github.com/SalGnt/jellyfin-plugin-themesongs) targets Jellyfin 12.0 and .NET 10.
It downloads TV themes for Jellyfin’s native theme player.

## Installation

1. In Dashboard → Plugins → Repositories, add this repository URL.

   ```text
   https://raw.githubusercontent.com/duncannah/jellyfin-plugin-themesongs/main/manifest.json
   ```

2. In the plugin catalog, install Theme Songs by `duncannah`.
3. Restart Jellyfin.
4. Open Dashboard → Plugins → Theme Songs.
5. Enter your Plex token and select a storage location. Save the configuration.
6. Run Dashboard → Scheduled Tasks → Sync TV theme songs.
7. For media library storage, scan the library after the sync.
8. Enable “Play theme songs” in the client’s display settings.

This fork shares the upstream plugin ID. If you switch from SalGnt’s release, remove the upstream repository from Jellyfin first.
After the update, enter a Plex token to resume downloads. The plugin ignores any previous URL template.

## Plex metadata API

Enter your Plex authentication token. The field masks the token on screen.
Jellyfin stores it in the plugin configuration. Restrict access to that file and its backups.

The plugin sends the token only to `metadata.provider.plex.tv`. It tries the TMDB ID first.
If no theme matches, it tries the IMDb ID. It uses TVDB IDs only to recover old cache entries.
The plugin never searches by title or queries other services for missing IDs.
You need no Plex server, metadata plugin, or separate metadata API key.

The plugin downloads the audio from the signed Plex URL. It accepts HTTPS downloads on Plex subdomains of `plex.tv` and `plexapp.com`.
It saves audio and discards the URL. Authentication errors, rate limits and temporary failures do not count as missing themes.
A rate limit pauses requests until the next eligible sync. The plugin honors `Retry-After` and defaults to one minute for HTTP 429.

## Storage

Jellyfin data directory is the default. The plugin stores audio in `data/themesongs/` and registers it as a native theme.
This works with read-only media. Each Jellyfin series ID owns its own cache entry, even if two series share an external ID.
The plugin reuses tracked TVDB files when a series still has the matching ID.

Media library directory saves `theme.mp3` in the series folder that Jellyfin supplies.
Jellyfin discovers the file during a library scan. The server needs write access to that folder.
If the write fails, the plugin logs the error and continues with other series.

Local themes take priority, including audio in `theme-music/`. Switching modes keeps existing files and uses the selected location for new downloads.
Reset removes tracked data files and their registrations. It leaves library files alone.
To replace cached themes with library copies, select media library storage, run reset, then sync and scan.

## Cache and sync configuration

| Setting | Default | Behavior |
| --- | --- | --- |
| Revalidate cached themes every (days) | 30 | Use conditional requests for data files when possible. Set to 0 to disable refresh. |
| Retry missing themes after (days) | 7 | Wait after a confirmed miss. A TMDB or IMDb ID change allows a new lookup. |
| Maximum concurrent downloads | 4 | Run 1 to 8 downloads at a time during sync. |
| Delete cached theme when a series is removed | true | Remove the data file for that series. |
| Delete orphaned cached themes during sync | true | Remove tracked data files after two consecutive syncs without the series. |

## Build

1. To build this plugin you will need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

2. Build the plugin with the following command:

   ```
   dotnet build -c Release
   ```

3. Place the built DLL (`Jellyfin.Plugin.ThemeSongs/bin/Release/net10.0/Jellyfin.Plugin.ThemeSongs.dll`) in the `plugins/ThemeSongs` folder (you might need to create it) of your Jellyfin install, then restart Jellyfin.

## Verification

Build with warnings as errors. Run the provider tests with simulated Plex responses. These tests need no token.

```sh
dotnet build -c Release -warnaserror
dotnet run -c Release --project tests/ProviderTests.csproj
```

Build the test plugin separately. It replaces the Plex HTTP client transport with simulated responses. Use the Release DLL from the main project for installation.

Run the smoke test with an extracted Jellyfin 12.0 server and an installed `ffmpeg`.

```sh
dotnet build -c Release tests/Smoke/Smoke.csproj
python3 tests/smoke-jellyfin12.py --server /path/to/jellyfin
```

The test starts a disposable server on a temporary port. It tests both storage modes, read-only media, missing themes, temporary failures, playback, refresh, restart and cleanup. Run it as a non-root user. It retains temporary data and logs at the printed path for inspection. It never connects to an existing server. Client autoplay still needs a manual check with “Play theme songs” enabled.

## Releasing

To release the plugin we recommend [JPRM](https://github.com/oddstr13/jellyfin-plugin-repository-manager), which builds and packages it in one step using the `build.yaml` in this repo:

```
jprm plugin build . --output ./artifacts
```

See the [JPRM documentation](https://github.com/oddstr13/jellyfin-plugin-repository-manager) for how to add the resulting zip to a plugin manifest (`manifest.json`) so it can be installed from the Jellyfin plugin catalog.

## Disclaimer

This plugin is provided as-is, with no warranty of any kind. The authors are not responsible for any data loss, service disruption, or other issues that may result from installing or using it. **Use at your own risk.**

### AI

Portions of this repository may include code generated or assisted by AI tools. All AI-generated contributions have been reviewed and, where appropriate, modified by the project maintainers. While reasonable efforts have been made to ensure correctness and quality, **users should independently verify the code before relying on it in production environments.**

## Licence

This plugin's code and packages are distributed under the MIT License. See [LICENSE](./LICENSE) for more information.
