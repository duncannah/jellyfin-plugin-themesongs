# Jellyfin Theme Songs Plugin

<a href="https://github.com/SalGnt/jellyfin-plugin-themesongs">
<img alt="MIT License" src="https://img.shields.io/github/license/SalGnt/jellyfin-plugin-themesongs.svg"/>
</a>
<a href="https://github.com/SalGnt/jellyfin-plugin-themesongs/releases">
<img alt="Current Release" src="https://img.shields.io/github/release/SalGnt/jellyfin-plugin-themesongs.svg"/>
</a>

## About

Fetches TV show theme songs from a configurable remote theme service and registers them as native Jellyfin [theme media](https://jellyfin.org/docs/general/server/media/movies#theme-media), so they play automatically when browsing to a show.

Themes are downloaded once per show (keyed by TheTVDB id) and cached in the server's data directory rather than the media library, so playback works offline, doesn't touch media shares, and never spins up a media disk just to browse the library.

## Installation

1. In **Dashboard → Plugins → Repositories**, add a manifest URL pointing to this plugin's `manifest.json` (see [Releasing](#releasing) for how to host one), then install **Theme Songs** from the catalog like any other plugin. Alternatively, copy `Jellyfin.Plugin.ThemeSongs.dll` directly into `<jellyfin config>/plugins/ThemeSongs/` and restart Jellyfin.
2. In **Dashboard → Plugins → Theme Songs**, set the theme URL template for your theme service.
3. Make sure your series have TheTVDB ids and that **"Play theme songs"** is enabled in the client's **Display settings**.
4. Optionally run the **Sync TV theme songs** task from **Dashboard → Scheduled Tasks** to fetch everything immediately.

## Configuration

| Setting                                      | Default | Description                                                          |
| -------------------------------------------- | ------- | -------------------------------------------------------------------- |
| Theme URL template                           | `-`     | `{tvdbId}` is replaced with the numeric TheTVDB id.                  |
| Revalidate cached themes every (days)        | `30`    | Conditional re-check of cached themes; `0` disables all re-fetching. |
| Retry missing themes after (days)            | `7`     | Backoff before retrying a 404'd series.                              |
| Maximum concurrent downloads                 | `4`     | Parallelism of the sync task (clamped to 1–8).                       |
| Delete cached theme when a series is removed | `true`  | Cleanup on library removal.                                          |
| Delete orphaned cached themes during sync    | `true`  | Removes themes with no matching series.                              |

## Build

1. To build this plugin you will need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

2. Build the plugin with the following command:

   ```
   dotnet build -c Release
   ```

3. Place the built DLL (`Jellyfin.Plugin.ThemeSongs/bin/Release/net10.0/Jellyfin.Plugin.ThemeSongs.dll`) in the `plugins/ThemeSongs` folder (you might need to create it) of your Jellyfin install, then restart Jellyfin.

## Verification

Build with warnings treated as errors:

```sh
dotnet build -c Release -warnaserror
```

Run the integration smoke test against an extracted Jellyfin **12.0** server and an installed `ffmpeg`:

```sh
python3 tests/smoke-jellyfin12.py --server /path/to/jellyfin
```

The test starts a disposable server and local HTTP theme fixture on temporary ports. It checks plugin loading, sync, both theme endpoints, audio streaming, metadata refresh, a full library scan, restart, reset, and series-removal cleanup. It retains temporary data and logs at the printed path for inspection. It never connects to an existing server. Client autoplay still needs a manual check with “Play theme songs” enabled.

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
