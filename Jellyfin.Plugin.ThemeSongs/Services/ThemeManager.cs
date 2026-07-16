using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ThemeSongs.Services;

/// <summary>
/// Orchestrates theme downloads and integrates cached themes into the library as
/// native <see cref="ExtraType.ThemeSong"/> extras, so every client that supports
/// "Play theme songs" picks them up without any client-side modification.
/// </summary>
public class ThemeManager
{
    private readonly ILibraryManager _libraryManager;
    private readonly IFileSystem _fileSystem;
    private readonly ThemeCache _cache;
    private readonly ThemeDownloader _downloader;
    private readonly ILogger<ThemeManager> _logger;
    private readonly ConcurrentDictionary<Guid, byte> _inFlight = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="ThemeManager"/> class.
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="fileSystem">Instance of the <see cref="IFileSystem"/> interface.</param>
    /// <param name="cache">The theme cache.</param>
    /// <param name="downloader">The theme downloader.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{ThemeManager}"/> interface.</param>
    public ThemeManager(
        ILibraryManager libraryManager,
        IFileSystem fileSystem,
        ThemeCache cache,
        ThemeDownloader downloader,
        ILogger<ThemeManager> logger)
    {
        _libraryManager = libraryManager;
        _fileSystem = fileSystem;
        _cache = cache;
        _downloader = downloader;
        _logger = logger;
    }

    /// <summary>
    /// Extracts the numeric TheTVDB id from a series, if present.
    /// </summary>
    /// <param name="series">The series.</param>
    /// <param name="tvdbId">The parsed id.</param>
    /// <returns><c>true</c> when the series has a valid numeric tvdb id.</returns>
    public static bool TryGetTvdbId(Series series, out long tvdbId)
    {
        tvdbId = 0;
        var raw = series.GetProviderId(MetadataProvider.Tvdb);
        return !string.IsNullOrEmpty(raw)
            && long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out tvdbId)
            && tvdbId > 0;
    }

    /// <summary>
    /// Downloads and links themes for every series in the library.
    /// </summary>
    /// <param name="progress">Progress reporter (0-100).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task representing the sync.</returns>
    public async Task SyncAllAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance!.Configuration;
        var allSeries = GetAllSeries();
        var candidates = new List<(Series Series, long TvdbId)>();
        foreach (var series in allSeries)
        {
            if (TryGetTvdbId(series, out var tvdbId))
            {
                candidates.Add((series, tvdbId));
            }
        }

        _logger.LogInformation("Syncing themes for {Count} series", candidates.Count);

        // Downloads (phase 1) are network-bound and can take far longer than
        // Jellyfin's library-update batching window (30s by default). Creating
        // each series' theme song item as soon as its download finished used to
        // spread item creation across that whole window, so the server flushed
        // a separate "added to library" notification per theme song instead of
        // one for the sync. Downloading first and creating library items together
        // afterwards (phase 2) keeps every creation inside a single batch.
        var themed = new ConcurrentBag<(Series Series, long TvdbId)>();
        var completed = 0;
        using (var semaphore = new SemaphoreSlim(Math.Clamp(config.MaxConcurrentDownloads, 1, 8)))
        {
            var downloadTasks = candidates.Select(async candidate =>
            {
                await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var hasTheme = await _downloader.EnsureThemeAsync(candidate.TvdbId, cancellationToken).ConfigureAwait(false);
                    if (hasTheme)
                    {
                        themed.Add(candidate);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Theme download failed for series {Name}", candidate.Series.Name);
                }
                finally
                {
                    semaphore.Release();
                    var done = Interlocked.Increment(ref completed);
                    progress?.Report(done * 50.0 / Math.Max(1, candidates.Count));
                }
            });

            try
            {
                await Task.WhenAll(downloadTasks).ConfigureAwait(false);

                await LinkThemesAsync(themed, progress, cancellationToken).ConfigureAwait(false);

                if (config.CleanOrphanedThemes)
                {
                    CleanOrphans(candidates.Select(c => c.TvdbId).ToHashSet());
                }
            }
            finally
            {
                _cache.SaveState();
            }
        }

        progress?.Report(100);
    }

    /// <summary>
    /// Registers and links theme songs for series whose theme is already
    /// downloaded. New audio items are created in a single batch so the server
    /// reports them as one library change instead of one per item.
    /// </summary>
    /// <param name="themed">Series with a confirmed cached theme.</param>
    /// <param name="progress">Progress reporter (0-100), continuing from the 50% mark left by downloads.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task representing the link pass.</returns>
    private async Task LinkThemesAsync(IReadOnlyCollection<(Series Series, long TvdbId)> themed, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var newAudios = new List<(Series Series, Audio Audio)>();

        foreach (var (series, tvdbId) in themed)
        {
            if (!_inFlight.TryAdd(series.Id, 0))
            {
                continue;
            }

            var (audio, isNew) = GetOrBuildAudioItem(series, tvdbId);
            if (isNew)
            {
                newAudios.Add((series, audio));
            }
            else
            {
                await EnsureExistingAudioLinkedAsync(audio, series, cancellationToken).ConfigureAwait(false);
                _inFlight.TryRemove(series.Id, out _);
            }
        }

        try
        {
            if (newAudios.Count > 0)
            {
                _libraryManager.CreateItems(newAudios.Select(x => (BaseItem)x.Audio).ToList(), null, cancellationToken);
                _logger.LogInformation("Registered {Count} theme songs", newAudios.Count);
            }

            var completed = 0;
            foreach (var (series, audio) in newAudios)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await FinalizeNewAudioItemAsync(audio, cancellationToken).ConfigureAwait(false);
                await EnsureLinkedAsync(series, audio.Id, cancellationToken).ConfigureAwait(false);

                completed++;
                progress?.Report(50 + (completed * 50.0 / Math.Max(1, newAudios.Count)));
            }
        }
        finally
        {
            foreach (var (series, _) in newAudios)
            {
                _inFlight.TryRemove(series.Id, out _);
            }
        }
    }

    /// <summary>
    /// Ensures a single series has its theme cached and linked. Used for
    /// event-driven syncs (new series added).
    /// </summary>
    /// <param name="series">The series.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task representing the sync.</returns>
    public async Task SyncSeriesAsync(Series series, CancellationToken cancellationToken)
    {
        if (!TryGetTvdbId(series, out var tvdbId))
        {
            return;
        }

        await SyncSeriesAsync(series, tvdbId, cancellationToken).ConfigureAwait(false);
        _cache.SaveState();
    }

    /// <summary>
    /// Relinks the cached theme of a series if a library scan rewrote its extras.
    /// Cheap: no network access, and a no-op unless the link is actually missing.
    /// </summary>
    /// <param name="series">The series.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task representing the repair.</returns>
    public async Task RepairLinkAsync(Series series, CancellationToken cancellationToken)
    {
        if (!TryGetTvdbId(series, out var tvdbId) || !_cache.HasTheme(tvdbId))
        {
            return;
        }

        if (!_inFlight.TryAdd(series.Id, 0))
        {
            return;
        }

        try
        {
            var audio = await EnsureAudioItemAsync(series, tvdbId, cancellationToken).ConfigureAwait(false);
            if (audio is not null)
            {
                await EnsureLinkedAsync(series, audio.Id, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _inFlight.TryRemove(series.Id, out _);
        }
    }

    /// <summary>
    /// Repairs theme links for all series, e.g. after a full library scan.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task representing the repair pass.</returns>
    public async Task RepairAllLinksAsync(CancellationToken cancellationToken)
    {
        foreach (var series in GetAllSeries())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await RepairLinkAsync(series, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to repair theme link for series {Name}", series.Name);
            }
        }
    }

    /// <summary>
    /// Removes the theme item (and optionally the cached file) when a series is
    /// deleted from the library.
    /// </summary>
    /// <param name="series">The removed series.</param>
    public void HandleSeriesRemoved(Series series)
    {
        if (!TryGetTvdbId(series, out var tvdbId))
        {
            return;
        }

        DeleteThemeItem(tvdbId);

        if (Plugin.Instance!.Configuration.CleanupOnSeriesRemoval)
        {
            _cache.Remove(tvdbId);
            _cache.SaveState();
        }
    }

    private async Task SyncSeriesAsync(Series series, long tvdbId, CancellationToken cancellationToken)
    {
        if (!_inFlight.TryAdd(series.Id, 0))
        {
            return;
        }

        try
        {
            var hasTheme = await _downloader.EnsureThemeAsync(tvdbId, cancellationToken).ConfigureAwait(false);
            if (!hasTheme)
            {
                return;
            }

            var audio = await EnsureAudioItemAsync(series, tvdbId, cancellationToken).ConfigureAwait(false);
            if (audio is not null)
            {
                await EnsureLinkedAsync(series, audio.Id, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _inFlight.TryRemove(series.Id, out _);
        }
    }

    private async Task<Audio?> EnsureAudioItemAsync(Series series, long tvdbId, CancellationToken cancellationToken)
    {
        var (audio, isNew) = GetOrBuildAudioItem(series, tvdbId);

        if (!isNew)
        {
            await EnsureExistingAudioLinkedAsync(audio, series, cancellationToken).ConfigureAwait(false);
            return audio;
        }

        _libraryManager.CreateItem(audio, null);
        await FinalizeNewAudioItemAsync(audio, cancellationToken).ConfigureAwait(false);
        return audio;
    }

    /// <summary>
    /// Looks up the theme's audio item, or builds (but does not create) a new
    /// one when it doesn't exist yet.
    /// </summary>
    private (Audio Audio, bool IsNew) GetOrBuildAudioItem(Series series, long tvdbId)
    {
        var path = _cache.GetThemePath(tvdbId);
        var id = _libraryManager.GetNewItemId(path, typeof(Audio));

        if (_libraryManager.GetItemById(id) is Audio existing)
        {
            return (existing, false);
        }

        var audio = new Audio
        {
            Id = id,
            Path = path,
            Name = string.IsNullOrEmpty(series.Name) ? "Theme Song" : series.Name + " - Theme Song",
            OwnerId = series.Id,
            ParentId = Guid.Empty,
            ExtraType = ExtraType.ThemeSong,
            DateCreated = DateTime.UtcNow,
            DateModified = DateTime.UtcNow
        };

        return (audio, true);
    }

    private async Task EnsureExistingAudioLinkedAsync(Audio existing, Series series, CancellationToken cancellationToken)
    {
        if (existing.OwnerId != series.Id || existing.ExtraType != ExtraType.ThemeSong)
        {
            existing.OwnerId = series.Id;
            existing.ExtraType = ExtraType.ThemeSong;
            await _libraryManager
                .UpdateItemAsync(existing, null!, ItemUpdateType.MetadataEdit, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task FinalizeNewAudioItemAsync(Audio audio, CancellationToken cancellationToken)
    {
        try
        {
            // Probe the file so container, duration and stream info are available for playback.
            await audio
                .RefreshMetadata(new MetadataRefreshOptions(new DirectoryService(_fileSystem)), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Playback can still work via transcoding; don't fail the sync.
            _logger.LogWarning(ex, "Failed to probe theme file {Path}", audio.Path);
        }

        _logger.LogInformation("Registered theme song {Name}", audio.Name);
    }

    private async Task EnsureLinkedAsync(Series series, Guid audioId, CancellationToken cancellationToken)
    {
        var extraIds = series.ExtraIds ?? [];
        if (extraIds.Contains(audioId))
        {
            return;
        }

        series.ExtraIds = [.. extraIds, audioId];
        await _libraryManager
            .UpdateItemAsync(series, series.GetParent(), ItemUpdateType.MetadataEdit, cancellationToken)
            .ConfigureAwait(false);
        _logger.LogDebug("Linked theme song to series {Name}", series.Name);
    }

    private void DeleteThemeItem(long tvdbId)
    {
        var path = _cache.GetThemePath(tvdbId);
        var id = _libraryManager.GetNewItemId(path, typeof(Audio));
        if (_libraryManager.GetItemById(id) is Audio audio)
        {
            try
            {
                _libraryManager.DeleteItem(audio, new DeleteOptions { DeleteFileLocation = false });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete theme item for tvdb id {TvdbId}", tvdbId);
            }
        }
    }

    /// <summary>
    /// Undoes everything the plugin has done: unlinks theme songs from every
    /// series, deletes the theme <see cref="Audio"/> library items, and wipes
    /// the on-disk cache and state. A subsequent sync starts from scratch.
    /// </summary>
    /// <param name="progress">Progress reporter (0-100).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task representing the reset.</returns>
    public async Task ResetAllAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var allSeries = GetAllSeries();
        var completed = 0;
        foreach (var series in allSeries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (TryGetTvdbId(series, out var tvdbId))
                {
                    await UnlinkThemeAsync(series, tvdbId, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to reset theme for series {Name}", series.Name);
            }
            finally
            {
                completed++;
                progress?.Report(completed * 100.0 / Math.Max(1, allSeries.Count));
            }
        }

        // Delete any theme items left over from series that no longer exist or lost their tvdb id.
        foreach (var tvdbId in _cache.GetCachedIds())
        {
            DeleteThemeItem(tvdbId);
        }

        _cache.ClearAll();
        progress?.Report(100);
    }

    private async Task UnlinkThemeAsync(Series series, long tvdbId, CancellationToken cancellationToken)
    {
        var path = _cache.GetThemePath(tvdbId);
        var audioId = _libraryManager.GetNewItemId(path, typeof(Audio));
        var extraIds = series.ExtraIds ?? [];
        if (!extraIds.Contains(audioId))
        {
            return;
        }

        series.ExtraIds = extraIds.Where(id => id != audioId).ToArray();
        await _libraryManager
            .UpdateItemAsync(series, series.GetParent(), ItemUpdateType.MetadataEdit, cancellationToken)
            .ConfigureAwait(false);
        _logger.LogDebug("Unlinked theme song from series {Name}", series.Name);
    }

    private void CleanOrphans(HashSet<long> activeTvdbIds)
    {
        foreach (var cachedId in _cache.GetCachedIds())
        {
            var state = _cache.GetState(cachedId);

            if (activeTvdbIds.Contains(cachedId))
            {
                state.MissingSince = null;
                continue;
            }

            if (state.MissingSince is null)
            {
                // Could be a genuine removal, or this sync racing a library scan
                // that hasn't finished indexing every series yet. Don't delete on
                // the first sighting; only act once a second sync confirms it.
                state.MissingSince = DateTimeOffset.UtcNow;
                _logger.LogDebug("Theme for tvdb id {TvdbId} has no matching series; will confirm on next sync before removing", cachedId);
                continue;
            }

            _logger.LogInformation("Removing orphaned theme for tvdb id {TvdbId}", cachedId);
            DeleteThemeItem(cachedId);
            _cache.Remove(cachedId);
        }
    }

    private List<Series> GetAllSeries()
    {
        return _libraryManager
            .GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Series],
                Recursive = true
            })
            .OfType<Series>()
            .ToList();
    }
}
