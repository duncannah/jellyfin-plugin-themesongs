using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ThemeSongs.Services;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.ThemeSongs.ScheduledTasks;

/// <summary>
/// Scheduled task that undoes everything the plugin has done: unlinks theme
/// songs from series and deletes the cached files. Manual trigger only.
/// </summary>
public class ResetThemesTask : IScheduledTask
{
    private readonly ThemeManager _themeManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="ResetThemesTask"/> class.
    /// </summary>
    /// <param name="themeManager">The theme manager.</param>
    public ResetThemesTask(ThemeManager themeManager)
    {
        _themeManager = themeManager;
    }

    /// <inheritdoc />
    public string Name => "Reset TV theme songs";

    /// <inheritdoc />
    public string Key => "ThemeSongsReset";

    /// <inheritdoc />
    public string Description => "Unlinks all theme songs from series and deletes the cached theme files. The next sync will re-download and re-link everything from scratch.";

    /// <inheritdoc />
    public string Category => "Theme Songs";

    /// <inheritdoc />
    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => _themeManager.ResetAllAsync(progress, cancellationToken);

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        // Destructive and manual-only: no default triggers.
        => [];
}
