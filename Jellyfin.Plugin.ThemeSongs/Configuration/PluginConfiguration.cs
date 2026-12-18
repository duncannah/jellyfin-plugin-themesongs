using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.ThemeSongs.Configuration;

/// <summary>
/// Plugin configuration for Theme Songs.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    public string PlexToken { get; set; } = string.Empty;

    public ThemeStorage Storage { get; set; } = ThemeStorage.DataDirectory;

    /// <summary>
    /// Gets or sets how often (in days) an already cached theme is revalidated
    /// against the remote service with a conditional request. 0 disables
    /// revalidation entirely: once downloaded, a theme is never fetched again.
    /// </summary>
    public int RefreshIntervalDays { get; set; } = 30;

    /// <summary>
    /// Gets or sets how long (in days) to wait before retrying a series whose
    /// theme was not found (HTTP 404) on the remote service.
    /// </summary>
    public int RetryNotFoundDays { get; set; } = 7;

    /// <summary>
    /// Gets or sets the maximum number of concurrent downloads during a sync.
    /// </summary>
    public int MaxConcurrentDownloads { get; set; } = 4;

    /// <summary>
    /// Gets or sets a value indicating whether the cached theme is deleted when
    /// the corresponding series is removed from the library.
    /// </summary>
    public bool CleanupOnSeriesRemoval { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether cached themes that no longer match
    /// any series in the library are deleted during a full sync.
    /// </summary>
    public bool CleanOrphanedThemes { get; set; } = true;
}

public enum ThemeStorage { DataDirectory, MediaLibrary }
