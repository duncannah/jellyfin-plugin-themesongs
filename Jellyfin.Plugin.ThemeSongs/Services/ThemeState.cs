using System;

namespace Jellyfin.Plugin.ThemeSongs.Services;

/// <summary>
/// Persisted download state for a single series theme.
/// </summary>
public class ThemeState
{
    public long? LegacyId { get; set; }

    public bool Managed { get; set; }

    public string? Source { get; set; }

    /// <summary>
    /// Gets or sets the ETag returned by the theme service, used for conditional requests.
    /// </summary>
    public string? ETag { get; set; }

    /// <summary>
    /// Gets or sets the Last-Modified value returned by the theme service.
    /// </summary>
    public string? LastModified { get; set; }

    /// <summary>
    /// Gets or sets when the remote service was last contacted for this theme.
    /// </summary>
    public DateTimeOffset? LastChecked { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the last request returned HTTP 404.
    /// </summary>
    public bool NotFound { get; set; }

    /// <summary>
    /// Gets or sets when this theme was first found to have no matching series
    /// during a full sync. Null while the series is present. A theme is only
    /// deleted once it is found orphaned on two consecutive syncs, so a single
    /// sync racing a concurrent library scan (or a series whose TVDB id hasn't
    /// resolved yet) can't wipe it out.
    /// </summary>
    public DateTimeOffset? MissingSince { get; set; }
}
