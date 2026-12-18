using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.ThemeSongs.Configuration;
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
    private readonly SemaphoreSlim _operations = new(1, 1);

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

    // Serialize library mutations with reset, repair and removal. Downloads within
    // a full sync still run concurrently, once per Jellyfin series.
    private async Task RunAsync(Func<Task> action, CancellationToken ct, bool save = true)
    {
        await _operations.WaitAsync(ct);
        try
        {
            await action();
        }
        finally
        {
            try
            {
                if (save) _cache.SaveState();
            }
            finally
            {
                _operations.Release();
            }
        }
    }

    public Task SyncAllAsync(IProgress<double>? progress, CancellationToken ct)
        => RunAsync(() => SyncAsync(GetAllSeries(), progress, true, ct), ct);

    public Task SyncSeriesAsync(Series series, CancellationToken ct)
        => RunAsync(() => SyncAsync([series], null, false, ct), ct);

    private async Task SyncAsync(List<Series> candidates, IProgress<double>? progress, bool full, CancellationToken ct)
    {
        var config = Plugin.Instance!.Configuration;
        _cache.EnsureCacheDirectory();
        foreach (var series in candidates)
        {
            _cache.GetState(series.Id, ThemeIds.From(series).Tvdb).MissingSince = null;
        }

        var themed = new ConcurrentBag<Series>();
        var completed = 0;
        var options = new ParallelOptions
        {
            CancellationToken = ct,
            MaxDegreeOfParallelism = Math.Clamp(config.MaxConcurrentDownloads, 1, 8)
        };
        await Parallel.ForEachAsync(candidates, options, async (series, token) =>
        {
            try
            {
                if (await PrepareAsync(series, config, token)) themed.Add(series);
            }
            catch (UnauthorizedAccessException)
            {
                _logger.LogWarning("Permission denied for theme of {Name}", series.Name);
            }
            catch (IOException ex)
            {
                _logger.LogWarning("Theme I/O failure for {Name} ({Type})", series.Name, ex.GetType().Name);
            }
            finally
            {
                progress?.Report(Interlocked.Increment(ref completed) * 50.0 / candidates.Count);
            }
        });

        await LinkThemesAsync(themed, progress, ct);
        if (full && config.CleanOrphanedThemes)
        {
            CleanOrphans(candidates.Select(s => s.Id).ToHashSet());
        }

        progress?.Report(100);
    }

    private async Task<bool> PrepareAsync(Series series, PluginConfiguration config, CancellationToken ct)
    {
        var state = _cache.GetState(series.Id);
        var path = _cache.GetThemePath(series.Id);
        if (HasLocalTheme(series))
        {
            if (state.Managed) DeleteThemeItem(series.Id);
            return false;
        }

        var cached = File.Exists(path);
        if (cached && !state.Managed)
        {
            _logger.LogWarning("Skipping untracked cache file for {Name}", series.Name);
            return false;
        }
        if (config.Storage == ThemeStorage.MediaLibrary)
        {
            if (cached) return true;
            if (state.Managed) DeleteThemeItem(series.Id);
            if (string.IsNullOrEmpty(series.Path) || !Path.IsPathFullyQualified(series.Path)) return false;
            path = Path.Combine(series.Path, "theme.mp3");
        }

        var available = await _downloader.EnsureThemeAsync(config, ThemeIds.From(series), path, state, cached, ct);
        state.Managed = available && config.Storage == ThemeStorage.DataDirectory;
        return state.Managed;
    }

    private static bool HasLocalTheme(Series series)
    {
        if (string.IsNullOrEmpty(series.Path) || !Path.IsPathFullyQualified(series.Path)) return false;
        foreach (var entry in Directory.EnumerateFileSystemEntries(series.Path))
        {
            if (Path.GetFileNameWithoutExtension(entry).Equals("theme", StringComparison.OrdinalIgnoreCase)
                && IsAudio(entry)) return true;
            if (Path.GetFileName(entry).Equals("theme-music", StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(entry) && Directory.EnumerateFiles(entry).Any(IsAudio)) return true;
        }

        return false;

        static bool IsAudio(string path) => MediaBrowser.Model.MimeTypes.GetMimeType(path)
            .StartsWith("audio/", StringComparison.OrdinalIgnoreCase);
    }

    // Create new items together to keep Jellyfin library notifications batched.
    private async Task LinkThemesAsync(IReadOnlyCollection<Series> themed, IProgress<double>? progress, CancellationToken ct)
    {
        var newAudios = new List<BaseItem>();
        foreach (var series in themed)
        {
            ct.ThrowIfCancellationRequested();
            var (audio, isNew) = GetOrBuildAudioItem(series);
            if (isNew) newAudios.Add(audio);
            else await EnsureExistingAudioLinkedAsync(audio, series, ct);
        }

        if (newAudios.Count == 0) return;
        _libraryManager.CreateItems(newAudios, null, ct);
        var completed = 0;
        foreach (Audio audio in newAudios)
        {
            await FinalizeNewAudioItemAsync(audio, ct);
            progress?.Report(50 + (++completed * 50.0 / newAudios.Count));
        }
    }

    public Task RepairLinkAsync(Series series, CancellationToken ct)
        => RunAsync(async () =>
        {
            if (!_cache.GetState(series.Id, ThemeIds.From(series).Tvdb).Managed
                || !File.Exists(_cache.GetThemePath(series.Id))) return;
            if (HasLocalTheme(series)) DeleteThemeItem(series.Id);
            else await LinkThemesAsync([series], null, ct);
        }, ct, save: false);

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

    public Task HandleSeriesRemovedAsync(Series series, CancellationToken ct)
        => RunAsync(() =>
        {
            if (_cache.GetState(series.Id).Managed) DeleteThemeItem(series.Id);
            if (Plugin.Instance!.Configuration.CleanupOnSeriesRemoval) _cache.Remove(series.Id);
            return Task.CompletedTask;
        }, ct);

    /// <summary>
    /// Looks up the theme's audio item, or builds (but does not create) a new
    /// one when it doesn't exist yet.
    /// </summary>
    private (Audio Audio, bool IsNew) GetOrBuildAudioItem(Series series)
    {
        var path = _cache.GetThemePath(series.Id);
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
        if (existing.OwnerId != series.Id || existing.ExtraType != ExtraType.ThemeSong || existing.ParentId != Guid.Empty)
        {
            existing.OwnerId = series.Id;
            existing.ExtraType = ExtraType.ThemeSong;
            existing.ParentId = Guid.Empty;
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

    private void DeleteThemeItem(Guid seriesId)
    {
        var path = _cache.GetThemePath(seriesId);
        var id = _libraryManager.GetNewItemId(path, typeof(Audio));
        if (_libraryManager.GetItemById(id) is Audio audio
            && string.Equals(audio.Path, path, StringComparison.Ordinal)
            && audio.ExtraType == ExtraType.ThemeSong)
        {
            try
            {
                _libraryManager.DeleteItem(audio, new DeleteOptions { DeleteFileLocation = false });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete theme item for series {SeriesId}", seriesId);
            }
        }
    }

    public Task ResetAllAsync(IProgress<double>? progress, CancellationToken ct)
        => RunAsync(() =>
        {
            foreach (var series in GetAllSeries())
                _cache.GetState(series.Id, ThemeIds.From(series).Tvdb);

            foreach (var id in _cache.Owners)
            {
                ct.ThrowIfCancellationRequested();
                if (_cache.GetState(id).Managed) DeleteThemeItem(id);
                _cache.Remove(id);
            }

            progress?.Report(100);
            return Task.CompletedTask;
        }, ct);

    private void CleanOrphans(HashSet<Guid> activeIds)
    {
        foreach (var cachedId in _cache.Owners)
        {
            var state = _cache.GetState(cachedId);

            if (activeIds.Contains(cachedId))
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
                _logger.LogDebug("Theme for series {SeriesId} has no matching series; will confirm on next sync before removing", cachedId);
                continue;
            }

            _logger.LogInformation("Removing orphaned theme for series {SeriesId}", cachedId);
            if (state.Managed) DeleteThemeItem(cachedId);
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
            .DistinctBy(series => series.Id)
            .ToList();
    }
}
