using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ThemeSongs.Services;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.ThemeSongs.ScheduledTasks;

/// <summary>
/// Scheduled task that downloads missing themes and links them to their series.
/// </summary>
public class SyncThemesTask : IScheduledTask
{
    private readonly ThemeManager _themeManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="SyncThemesTask"/> class.
    /// </summary>
    /// <param name="themeManager">The theme manager.</param>
    public SyncThemesTask(ThemeManager themeManager)
    {
        _themeManager = themeManager;
    }

    /// <inheritdoc />
    public string Name => "Sync TV theme songs";

    /// <inheritdoc />
    public string Key => "ThemeSongsSync";

    /// <inheritdoc />
    public string Description => "Downloads missing TV show theme songs from the configured theme service and registers them as theme songs.";

    /// <inheritdoc />
    public string Category => "Theme Songs";

    /// <inheritdoc />
    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => _themeManager.SyncAllAsync(progress, cancellationToken);

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        // Populates the cache on first run after install; cheap on later
        // startups because EnsureThemeAsync skips fresh cached themes.
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.StartupTrigger
        };

        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.IntervalTrigger,
            IntervalTicks = TimeSpan.FromHours(24).Ticks
        };
    }
}
