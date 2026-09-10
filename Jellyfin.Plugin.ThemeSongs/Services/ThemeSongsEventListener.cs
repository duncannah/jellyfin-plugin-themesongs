using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ThemeSongs.Services;

/// <summary>
/// Keeps themes in sync with library changes:
/// downloads a theme when a series is added, repairs the theme-song link when a
/// metadata refresh removes a cached theme record, and cleans up on removal.
/// </summary>
public sealed class ThemeSongsEventListener : IHostedService, IDisposable
{
    private const string LibraryScanTaskKey = "RefreshLibrary";

    private readonly ILibraryManager _libraryManager;
    private readonly ITaskManager _taskManager;
    private readonly ThemeManager _themeManager;
    private readonly ILogger<ThemeSongsEventListener> _logger;
    private readonly CancellationTokenSource _cts = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="ThemeSongsEventListener"/> class.
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="taskManager">Instance of the <see cref="ITaskManager"/> interface.</param>
    /// <param name="themeManager">The theme manager.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{ThemeSongsEventListener}"/> interface.</param>
    public ThemeSongsEventListener(
        ILibraryManager libraryManager,
        ITaskManager taskManager,
        ThemeManager themeManager,
        ILogger<ThemeSongsEventListener> logger)
    {
        _libraryManager = libraryManager;
        _taskManager = taskManager;
        _themeManager = themeManager;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // No task queueing here: plugin scheduled tasks are not registered with
        // the TaskManager until after the host has started, so queueing one from
        // an IHostedService would crash server startup. The initial sync is
        // handled by SyncThemesTask's startup trigger instead.
        _libraryManager.ItemAdded += OnItemAdded;
        _libraryManager.ItemUpdated += OnItemUpdated;
        _libraryManager.ItemRemoved += OnItemRemoved;
        _taskManager.TaskCompleted += OnTaskCompleted;

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded -= OnItemAdded;
        _libraryManager.ItemUpdated -= OnItemUpdated;
        _libraryManager.ItemRemoved -= OnItemRemoved;
        _taskManager.TaskCompleted -= OnTaskCompleted;
        _cts.Cancel();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose() => _cts.Dispose();

    private void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        if (e.Item is Series series)
        {
            RunInBackground(() => _themeManager.SyncSeriesAsync(series, _cts.Token), series.Name);
        }
    }

    private void OnItemUpdated(object? sender, ItemChangeEventArgs e)
    {
        if (e.Item is Series series)
        {
            // Jellyfin 12 deletes extras absent from the media directory during
            // refresh. Restore the cached audio record and its ownership.
            RunInBackground(() => _themeManager.RepairLinkAsync(series, _cts.Token), series.Name);
        }
    }

    private void OnItemRemoved(object? sender, ItemChangeEventArgs e)
    {
        if (e.Item is Series series)
        {
            try
            {
                _themeManager.HandleSeriesRemoved(series);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Theme cleanup failed for removed series {Name}", series.Name);
            }
        }
    }

    private void OnTaskCompleted(object? sender, TaskCompletionEventArgs e)
    {
        if (string.Equals(e.Task.ScheduledTask.Key, LibraryScanTaskKey, StringComparison.Ordinal))
        {
            RunInBackground(() => _themeManager.RepairAllLinksAsync(_cts.Token), "library scan repair");
        }
    }

    private void RunInBackground(Func<Task> action, string context)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Background theme operation failed ({Context})", context);
            }
        });
    }
}
