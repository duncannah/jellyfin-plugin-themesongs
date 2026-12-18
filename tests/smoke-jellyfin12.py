#!/usr/bin/env python3
"""Exercise the built plugin on a disposable Jellyfin 12 server (Python stdlib only)."""
import argparse
import functools
import http.server
import json
import os
from pathlib import Path
import shutil
import socket
import subprocess
import tempfile
import threading
import time
import urllib.error
import urllib.request
import uuid

PLUGIN_ID = '511e6f85-5f50-49d0-980b-06ecafcf3596'


def free_port():
    with socket.socket() as sock:
        sock.bind(('127.0.0.1', 0))
        return sock.getsockname()[1]


def eventually(action, description, timeout=120):
    deadline = time.monotonic() + timeout
    last_error = None
    while time.monotonic() < deadline:
        try:
            result = action()
            if result:
                return result
        except (urllib.error.URLError, AssertionError, ConnectionError) as error:
            last_error = error
        time.sleep(0.5)
    raise AssertionError(f'Timed out: {description}; last error: {last_error}')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--server', type=Path, required=True, help='Path to the Jellyfin 12 executable')
    parser.add_argument('--plugin', type=Path, default=Path('tests/Smoke/bin/Release/net10.0/Jellyfin.Plugin.ThemeSongs.dll'))
    parser.add_argument('--upgrade-from', type=Path, help='Optional Jellyfin 10.11 executable for an upgrade test')
    parser.add_argument('--legacy-plugin', type=Path, help='10.11 plugin DLL; required with --upgrade-from')
    parser.add_argument('--ffmpeg', default=shutil.which('ffmpeg'))
    args = parser.parse_args()
    assert args.plugin.is_file(), f'Build the plugin first: {args.plugin}'
    assert args.ffmpeg, 'ffmpeg is required to generate and probe the fixture'
    assert not args.upgrade_from or (args.legacy_plugin and args.legacy_plugin.is_file()), '--legacy-plugin required'
    active_server = args.upgrade_from or args.server
    root = Path(tempfile.mkdtemp(prefix='themesongs-smoke-'))
    print(f'Test data and logs: {root}', flush=True)
    port = free_port()
    token = None
    auth = f'MediaBrowser Client="ThemeSongsSmoke", Device="Test", DeviceId="{uuid.uuid4()}", Version="1.0"'
    server = None
    fixture_server = None
    log = (root / 'server.log').open('a')

    def api(path, method='GET', data=None, raw=False):
        headers = {'Authorization': auth + (f', Token="{token}"' if token else '')}
        if data is not None:
            headers['Content-Type'] = 'application/json'
        request = urllib.request.Request(
            f'http://127.0.0.1:{port}/{path}', method=method,
            data=json.dumps(data).encode() if data is not None else None, headers=headers)
        with urllib.request.urlopen(request, timeout=30) as response:
            body = response.read()
            return body if raw else json.loads(body) if body else None

    def start():
        nonlocal server
        server = subprocess.Popen([
            str(active_server.resolve()), '--nowebclient', '--datadir', str(root / 'data'),
            '--configdir', str(root / 'config'), '--cachedir', str(root / 'cache'),
            '--logdir', str(root / 'logs'), '--ffmpeg', args.ffmpeg,
        ], env=dict(os.environ, THEME_FIXTURE=str(fixture)), stdout=log, stderr=subprocess.STDOUT)
        eventually(lambda: api('System/Info/Public').get('Version'), 'server startup')

    def stop():
        if server and server.poll() is None:
            server.terminate()
            try:
                server.wait(timeout=30)
            except subprocess.TimeoutExpired:
                server.kill()
                server.wait()

    def run_task(key):
        task = next(t for t in api('ScheduledTasks') if t['Key'] == key)
        eventually(lambda: api(f'ScheduledTasks/{task["Id"]}')['State'] == 'Idle', f'{key} idle')
        before = api(f'ScheduledTasks/{task["Id"]}').get('LastExecutionResult')
        api(f'ScheduledTasks/Running/{task["Id"]}', 'POST')

        def finished():
            current = api(f'ScheduledTasks/{task["Id"]}')
            result = current.get('LastExecutionResult')
            if current['State'] != 'Idle' or not result or result == before:
                return False
            assert result['Status'] == 'Completed', result
            return True

        eventually(finished, f'{key} completion')

    try:
        (root / 'config').mkdir()
        (root / 'config/network.xml').write_text(
            f'<NetworkConfiguration><InternalHttpPort>{port}</InternalHttpPort>'
            '<EnableIPv6>false</EnableIPv6><EnableRemoteAccess>false</EnableRemoteAccess>'
            '<AutoDiscovery>false</AutoDiscovery></NetworkConfiguration>')
        plugin_dir = root / 'data/plugins/ThemeSongs'
        plugin_dir.mkdir(parents=True)
        shutil.copy2(args.legacy_plugin if args.upgrade_from else args.plugin, plugin_dir / args.plugin.name)
        fixture = root / 'fixture'
        fixture.mkdir()
        subprocess.run([args.ffmpeg, '-hide_banner', '-loglevel', 'error', '-f', 'lavfi',
                        '-i', 'sine=frequency=440:duration=2', str(fixture / '12345.mp3')], check=True)
        series_path = root / 'media/Smoke Series'
        series_path.mkdir(parents=True)
        legacy_id = '<uniqueid type="tvdb">12345</uniqueid>' if args.upgrade_from else ''
        (series_path / 'tvshow.nfo').write_text(
            '<tvshow><title>Smoke Series</title><uniqueid type="tmdb" default="true">12345</uniqueid>'
            + legacy_id + '</tvshow>')
        episode = series_path / 'Smoke Series S01E01.mp4'
        subprocess.run([args.ffmpeg, '-hide_banner', '-loglevel', 'error', '-f', 'lavfi',
                        '-i', 'color=c=black:s=160x90:d=1', '-c:v', 'mpeg4', str(episode)], check=True)
        series_path.chmod(0o555)
        status = fixture / 'status'
        status.write_text('200')
        requests = fixture / 'requests'
        if args.upgrade_from:
            # Only the unmodified 10.11 plugin needs a local web server.
            fixture_server = http.server.ThreadingHTTPServer(('127.0.0.1', 0),
                functools.partial(http.server.SimpleHTTPRequestHandler, directory=str(fixture)))
            threading.Thread(target=fixture_server.serve_forever, daemon=True).start()
        start()
        info = api('System/Info/Public')
        assert info['Version'].startswith('10.11.' if args.upgrade_from else '12.'), info['Version']
        api('Startup/Configuration', 'POST', {'UICulture': 'en-US', 'MetadataCountryCode': 'US', 'PreferredMetadataLanguage': 'en'})
        api('Startup/User')
        password = str(uuid.uuid4())
        api('Startup/User', 'POST', {'Name': 'smoke', 'Password': password})
        api('Startup/RemoteAccess', 'POST', {'EnableRemoteAccess': False, 'EnableAutomaticPortMapping': False})
        api('Startup/Complete', 'POST')
        token = api('Users/AuthenticateByName', 'POST', {'Username': 'smoke', 'Pw': password})['AccessToken']
        plugins = api('Plugins')
        assert any(uuid.UUID(p['Id']) == uuid.UUID(PLUGIN_ID) and p['Status'] == 'Active' for p in plugins), plugins
        config = api(f'Plugins/{PLUGIN_ID}/Configuration')
        config.update(RefreshIntervalDays=0)
        if args.upgrade_from:
            config.update(ThemeUrlTemplate=f'http://127.0.0.1:{fixture_server.server_port}/{{tvdbId}}.mp3')
        else:
            assert config['Storage'] == 'DataDirectory'
            assert 'Provider' not in config and 'ThemeUrlTemplate' not in config
            config.update(PlexToken='fixture-token')
        api(f'Plugins/{PLUGIN_ID}/Configuration', 'POST', config)
        api('Library/VirtualFolders?name=Smoke&collectionType=tvshows&refreshLibrary=false', 'POST', {
            'LibraryOptions': {'PathInfos': [{'Path': str(root / 'media')}],
                               'TypeOptions': [{'Type': kind, 'MetadataFetchers': [], 'ImageFetchers': []}
                                               for kind in ('Series', 'Season', 'Episode')],
                               'EnableRealtimeMonitor': False, 'EnableInternetProviders': False,
                               'SaveLocalMetadata': False, 'EnableAutomaticSeriesGrouping': False}})
        run_task('RefreshLibrary')
        series = eventually(lambda: api('Items?Recursive=true&IncludeItemTypes=Series')['Items'], 'series scan')[0]
        series_id = series['Id']
        if not args.upgrade_from:
            ids = api(f'Items?Ids={series_id}&Fields=ProviderIds')['Items'][0]['ProviderIds']
            assert ids['Tmdb'] == '12345' and 'Tvdb' not in ids and 'Imdb' not in ids, ids
        run_task('ThemeSongsSync')

        def theme():
            items = api(f'Items/{series_id}/ThemeSongs')['Items']
            assert len(items) == 1, items
            return items[0]

        audio = eventually(theme, 'theme registration')
        audio_id = audio['Id']
        media = api(f'Items/{series_id}/ThemeMedia')
        assert media['ThemeSongsResult']['Items'][0]['Id'] == audio_id, media
        streamed = api(f'Audio/{audio_id}/stream?static=true', raw=True)
        assert streamed == (fixture / '12345.mp3').read_bytes(), 'Stream differs from downloaded theme'
        print('PASS: sync, ThemeSongs/ThemeMedia endpoints, and audio streaming', flush=True)
        assert not (series_path / 'theme.mp3').exists()
        filename = '12345.mp3' if args.upgrade_from else uuid.UUID(series_id).hex + '.mp3'
        cached_file = next((root / 'data').rglob(filename))
        unrelated = cached_file.parent / '9999.mp3'
        unrelated.write_bytes(b'keep')
        cached_mtime = cached_file.stat().st_mtime_ns
        if args.upgrade_from:
            stop()
            shutil.copy2(args.plugin, plugin_dir / args.plugin.name)
            # Jellyfin maintains metadata for sideloaded plugins: install the new ABI.
            (plugin_dir / 'meta.json').unlink(missing_ok=True)
            active_server = args.server
            start()
            assert api('System/Info/Public')['Version'].startswith('12.')
            run_task('ThemeSongsSync')
            assert eventually(theme, 'theme after 10.11 upgrade')['Id'] == audio_id
            assert cached_file.stat().st_mtime_ns == cached_mtime, 'Upgrade downloaded a fresh theme'
            print('PASS: upgrade from Jellyfin 10.11 preserves registration and cached MP3', flush=True)

        def registrations():
            return (root / 'server.log').read_text().count('Registered theme song ')

        before = registrations()
        api(f'Items/{series_id}/Refresh?Recursive=true&MetadataRefreshMode=FullRefresh&ImageRefreshMode=None&ReplaceAllMetadata=true', 'POST')
        eventually(lambda: registrations() > before, 'individual metadata refresh completion')
        assert eventually(theme, 'repair after individual metadata refresh')['Id'] == audio_id
        print('PASS: individual metadata refresh repairs the theme', flush=True)
        run_task('RefreshLibrary')
        assert eventually(theme, 'repair after full scan')['Id'] == audio_id
        assert episode.exists(), 'Scan modified source media'
        print('PASS: theme survives metadata refresh and full library scan', flush=True)
        stop()
        start()
        assert eventually(theme, 'theme after restart')['Id'] == audio_id
        assert api(f'Audio/{audio_id}/stream?static=true', raw=True) == streamed
        run_task('ThemeSongsSync')
        assert cached_file.stat().st_mtime_ns == cached_mtime, 'Restart downloaded a fresh theme'
        print('PASS: restart and cached playback', flush=True)
        config = api(f'Plugins/{PLUGIN_ID}/Configuration')
        config.update(Storage='MediaLibrary', PlexToken='fixture-token')
        api(f'Plugins/{PLUGIN_ID}/Configuration', 'POST', config)
        run_task('ThemeSongsSync')
        assert cached_file.exists() and not (series_path / 'theme.mp3').exists()
        assert theme()['Id'] == audio_id
        run_task('ThemeSongsReset')
        assert api(f'Items/{series_id}/ThemeSongs')['Items'] == []
        assert not cached_file.exists() and unrelated.read_bytes() == b'keep', 'Reset left cached theme'
        assert episode.exists(), 'Reset deleted source media'
        print('PASS: reset removes registration/cache and preserves source media', flush=True)
        run_task('ThemeSongsSync')
        local = series_path / 'theme.mp3'
        assert not local.exists(), 'Write to read-only folder succeeded'
        series_path.chmod(0o755)
        for code, expected in [('401', 2), ('503', 2), ('404', 1)]:
            status.write_text(code)
            run_task('ThemeSongsSync')
            run_task('ThemeSongsSync')
            assert requests.read_text().splitlines().count(code) == expected
            assert not local.exists()
        run_task('ThemeSongsReset')
        status.write_text('200')
        run_task('ThemeSongsSync')
        assert local.read_bytes() == streamed
        local.write_bytes(streamed + b'user')
        before = requests.read_text()
        run_task('ThemeSongsSync')
        assert requests.read_text() == before and local.read_bytes() == streamed + b'user'
        config.update(Storage='DataDirectory')
        api(f'Plugins/{PLUGIN_ID}/Configuration', 'POST', config)
        run_task('RefreshLibrary')
        run_task('ThemeSongsSync')
        eventually(theme, 'native discovery')
        run_task('ThemeSongsReset')
        assert local.read_bytes() == streamed + b'user' and not cached_file.exists()
        assert unrelated.read_bytes() == b'keep'
        print('PASS: read-only library, mode switches, native discovery and preservation', flush=True)
        local.unlink()
        run_task('RefreshLibrary')
        run_task('ThemeSongsSync')
        eventually(theme, 'sync after reset')
        # An ungrouped second series with the same external ID must have its own
        # registration. Removing either owner must preserve the other file.
        duplicate_path = root / 'media/Smoke Series Copy'
        duplicate_path.mkdir()
        shutil.copy2(series_path / 'tvshow.nfo', duplicate_path / 'tvshow.nfo')
        shutil.copy2(episode, duplicate_path / 'Smoke Series Copy S01E01.mp4')
        run_task('RefreshLibrary')
        run_task('ThemeSongsSync')
        all_series = api('Items?Recursive=true&IncludeItemTypes=Series')['Items']
        assert len(all_series) == 2, all_series
        duplicate_id = next(s['Id'] for s in all_series if s['Id'] != series_id)
        original_audio = eventually(theme, 'original theme after duplicate series added')
        duplicate_themes = api(f'Items/{duplicate_id}/ThemeSongs')['Items']
        assert len(duplicate_themes) == 1, duplicate_themes
        duplicate_audio_id = duplicate_themes[0]['Id']
        assert duplicate_audio_id != original_audio['Id'], 'Different owners share an audio record'
        assert api(f'Audio/{duplicate_audio_id}/stream?static=true', raw=True) == streamed
        api(f'Items/{duplicate_id}', 'DELETE')
        assert eventually(theme, 'original theme after duplicate removal')['Id'] == original_audio['Id']
        assert api(f'Audio/{original_audio["Id"]}/stream?static=true', raw=True) == streamed
        print('PASS: independent registrations and cleanup for duplicate external IDs', flush=True)
        api(f'Items/{series_id}', 'DELETE')
        eventually(lambda: not cached_file.exists(), 'cache cleanup after series removal')
        print('PASS: resync and series-removal cleanup', flush=True)
    finally:
        if 'series_path' in locals() and series_path.exists():
            series_path.chmod(0o755)
        stop()
        if fixture_server:
            fixture_server.shutdown()
            fixture_server.server_close()
        log.close()
        # Retain isolated data/logs for diagnosis; never touch an existing server.


if __name__ == '__main__':
    main()
