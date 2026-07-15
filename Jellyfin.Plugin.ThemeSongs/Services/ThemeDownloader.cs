using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ThemeSongs.Services;

/// <summary>
/// Downloads theme files from the configured theme service into the local cache,
/// using conditional requests and negative caching to keep remote traffic minimal.
/// </summary>
public class ThemeDownloader
{
    private const long MaxThemeSizeBytes = 64 * 1024 * 1024;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ThemeCache _cache;
    private readonly ILogger<ThemeDownloader> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ThemeDownloader"/> class.
    /// </summary>
    /// <param name="httpClientFactory">Instance of the <see cref="IHttpClientFactory"/> interface.</param>
    /// <param name="cache">The theme cache.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{ThemeDownloader}"/> interface.</param>
    public ThemeDownloader(IHttpClientFactory httpClientFactory, ThemeCache cache, ILogger<ThemeDownloader> logger)
    {
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _logger = logger;
    }

    /// <summary>
    /// Ensures the theme for a series is present in the cache, downloading or
    /// revalidating it if necessary. Never touches the network when the cached
    /// copy is fresh or a recent 404 is remembered.
    /// </summary>
    /// <param name="tvdbId">The numeric TheTVDB id of the series.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><c>true</c> if a cached theme file is available after the call.</returns>
    public async Task<bool> EnsureThemeAsync(long tvdbId, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance!.Configuration;
        var path = _cache.GetThemePath(tvdbId);
        var state = _cache.GetState(tvdbId);
        var hasFile = File.Exists(path);
        var now = DateTimeOffset.UtcNow;

        if (hasFile)
        {
            if (config.RefreshIntervalDays <= 0
                || (state.LastChecked is not null && now - state.LastChecked < TimeSpan.FromDays(config.RefreshIntervalDays)))
            {
                return true;
            }
        }
        else if (state.NotFound
            && state.LastChecked is not null
            && now - state.LastChecked < TimeSpan.FromDays(Math.Max(1, config.RetryNotFoundDays)))
        {
            return false;
        }

        if (!TryBuildUrl(config.ThemeUrlTemplate, tvdbId, out var url))
        {
            return hasFile;
        }

        try
        {
            return await DownloadAsync(url, path, state, hasFile, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            // Transient failure: keep LastChecked untouched so the next sync retries.
            _logger.LogWarning(ex, "Failed to download theme for tvdb id {TvdbId} from {Url}", tvdbId, url);
            return hasFile;
        }
    }

    private static bool TryBuildUrl(string template, long tvdbId, out Uri url)
    {
        var built = template.Replace(
            "{tvdbId}",
            tvdbId.ToString(CultureInfo.InvariantCulture),
            StringComparison.OrdinalIgnoreCase);

        if (Uri.TryCreate(built, UriKind.Absolute, out var parsed)
            && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps))
        {
            url = parsed;
            return true;
        }

        url = null!;
        return false;
    }

    private async Task<bool> DownloadAsync(Uri url, string path, ThemeState state, bool hasFile, CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient(NamedClient.Default);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        if (hasFile)
        {
            if (!string.IsNullOrEmpty(state.ETag)
                && EntityTagHeaderValue.TryParse(state.ETag, out var etag))
            {
                request.Headers.IfNoneMatch.Add(etag);
            }

            if (!string.IsNullOrEmpty(state.LastModified)
                && DateTimeOffset.TryParse(state.LastModified, CultureInfo.InvariantCulture, DateTimeStyles.None, out var lastModified))
            {
                request.Headers.IfModifiedSince = lastModified;
            }
        }

        using var response = await client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow;

        if (response.StatusCode == HttpStatusCode.NotModified)
        {
            state.LastChecked = now;
            state.NotFound = false;
            return true;
        }

        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            // Keep an already cached copy if the service dropped the theme.
            state.LastChecked = now;
            state.NotFound = !hasFile;
            return hasFile;
        }

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Theme service returned {Status} for {Url}", response.StatusCode, url);
            return hasFile;
        }

        if (response.Content.Headers.ContentLength is > MaxThemeSizeBytes)
        {
            _logger.LogWarning("Theme at {Url} exceeds the size limit, skipping", url);
            return hasFile;
        }

        _cache.EnsureCacheDirectory();
        var tmpPath = path + ".tmp";
        try
        {
            var fileOptions = new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous
            };

            using (var fileStream = new FileStream(tmpPath, fileOptions))
            using (var httpStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            {
                await httpStream.CopyToAsync(fileStream, cancellationToken).ConfigureAwait(false);
                if (fileStream.Length == 0 || fileStream.Length > MaxThemeSizeBytes)
                {
                    _logger.LogWarning("Theme at {Url} is empty or too large, discarding", url);
                    return hasFile;
                }
            }

            File.Move(tmpPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try
                {
                    File.Delete(tmpPath);
                }
                catch (IOException)
                {
                }
            }
        }

        state.ETag = response.Headers.ETag?.ToString();
        state.LastModified = response.Content.Headers.LastModified?.ToString("R", CultureInfo.InvariantCulture);
        state.LastChecked = now;
        state.NotFound = false;
        _logger.LogInformation("Downloaded theme {Path} from {Url}", path, url);
        return true;
    }
}
