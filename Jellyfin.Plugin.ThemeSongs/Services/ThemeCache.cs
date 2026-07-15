using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MediaBrowser.Controller;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ThemeSongs.Services;

/// <summary>
/// Manages the on-disk theme cache and its persisted download state.
/// Files live under the server data directory (typically on the system/config
/// disk), never inside the media libraries.
/// </summary>
public class ThemeCache
{
    private readonly ILogger<ThemeCache> _logger;
    private readonly string _stateFilePath;
    private readonly object _saveLock = new();
    private ConcurrentDictionary<long, ThemeState>? _state;

    /// <summary>
    /// Initializes a new instance of the <see cref="ThemeCache"/> class.
    /// </summary>
    /// <param name="applicationPaths">Instance of the <see cref="IServerApplicationPaths"/> interface.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{ThemeCache}"/> interface.</param>
    public ThemeCache(IServerApplicationPaths applicationPaths, ILogger<ThemeCache> logger)
    {
        _logger = logger;
        CacheDirectory = Path.Combine(applicationPaths.DataPath, "themesongs");
        _stateFilePath = Path.Combine(CacheDirectory, "state.json");
    }

    /// <summary>
    /// Gets the directory holding the cached theme files.
    /// </summary>
    public string CacheDirectory { get; }

    /// <summary>
    /// Gets the cache file path for a series theme.
    /// </summary>
    /// <param name="tvdbId">The numeric TheTVDB id of the series.</param>
    /// <returns>The absolute path of the cached theme file.</returns>
    public string GetThemePath(long tvdbId)
        => Path.Combine(CacheDirectory, tvdbId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".mp3");

    /// <summary>
    /// Gets a value indicating whether a theme is cached for the given series.
    /// </summary>
    /// <param name="tvdbId">The numeric TheTVDB id of the series.</param>
    /// <returns><c>true</c> if a cached file exists.</returns>
    public bool HasTheme(long tvdbId) => File.Exists(GetThemePath(tvdbId));

    /// <summary>
    /// Gets the persisted state for a series, creating it if missing.
    /// </summary>
    /// <param name="tvdbId">The numeric TheTVDB id of the series.</param>
    /// <returns>The state entry.</returns>
    public ThemeState GetState(long tvdbId)
        => LoadState().GetOrAdd(tvdbId, static _ => new ThemeState());

    /// <summary>
    /// Removes a cached theme file and its state entry.
    /// </summary>
    /// <param name="tvdbId">The numeric TheTVDB id of the series.</param>
    public void Remove(long tvdbId)
    {
        LoadState().TryRemove(tvdbId, out _);
        var path = GetThemePath(tvdbId);
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                _logger.LogInformation("Deleted cached theme {Path}", path);
            }
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Unable to delete cached theme {Path}", path);
        }
    }

    /// <summary>
    /// Enumerates the tvdb ids of all cached theme files.
    /// </summary>
    /// <returns>The cached ids.</returns>
    public IEnumerable<long> GetCachedIds()
    {
        if (!Directory.Exists(CacheDirectory))
        {
            return [];
        }

        return Directory.EnumerateFiles(CacheDirectory, "*.mp3")
            .Select(f => long.TryParse(Path.GetFileNameWithoutExtension(f), out var id) ? id : -1)
            .Where(id => id > 0)
            .ToList();
    }

    /// <summary>
    /// Ensures the cache directory exists.
    /// </summary>
    public void EnsureCacheDirectory() => Directory.CreateDirectory(CacheDirectory);

    /// <summary>
    /// Deletes the entire cache directory (theme files, temp files and the
    /// persisted download state) and clears the in-memory state.
    /// </summary>
    public void ClearAll()
    {
        LoadState().Clear();

        try
        {
            if (Directory.Exists(CacheDirectory))
            {
                Directory.Delete(CacheDirectory, recursive: true);
                _logger.LogInformation("Deleted theme cache directory {Path}", CacheDirectory);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Unable to delete theme cache directory {Path}", CacheDirectory);
        }
    }

    /// <summary>
    /// Persists the download state to disk atomically.
    /// </summary>
    public void SaveState()
    {
        var state = LoadState();
        lock (_saveLock)
        {
            try
            {
                EnsureCacheDirectory();
                var tmp = _stateFilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tmp, _stateFilePath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Unable to persist theme state to {Path}", _stateFilePath);
            }
        }
    }

    private ConcurrentDictionary<long, ThemeState> LoadState()
    {
        if (_state is not null)
        {
            return _state;
        }

        lock (_saveLock)
        {
            if (_state is not null)
            {
                return _state;
            }

            var state = new ConcurrentDictionary<long, ThemeState>();
            try
            {
                if (File.Exists(_stateFilePath))
                {
                    var parsed = JsonSerializer.Deserialize<Dictionary<long, ThemeState>>(File.ReadAllText(_stateFilePath));
                    if (parsed is not null)
                    {
                        foreach (var (key, value) in parsed)
                        {
                            state[key] = value;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Unable to read theme state from {Path}, starting fresh", _stateFilePath);
            }

            _state = state;
            return state;
        }
    }
}
