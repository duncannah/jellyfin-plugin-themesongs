using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ThemeSongs.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ThemeSongs.Services;

public sealed class ThemeDownloader : IDisposable
{
    // Do not install HTTP logging handlers on signed requests. Never forward a
    // custom authentication header through an automatic redirect.
    private readonly HttpClient _plex;
    private readonly ILogger<ThemeDownloader> _logger;
    private readonly object _gate = new();
    private DateTimeOffset _retryAfter;

    public ThemeDownloader(ILogger<ThemeDownloader> logger)
        : this(logger, new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
    {
    }

    internal ThemeDownloader(ILogger<ThemeDownloader> logger, HttpMessageHandler handler)
    {
        _logger = logger;
        _plex = new(handler);
    }

    public void Dispose() => _plex.Dispose();

    internal async Task<bool> EnsureThemeAsync(PluginConfiguration config, ThemeIds ids, string path,
        ThemeState state, bool hasFile, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var source = string.Join('|', ids.PlexGuids());
        if (source.Length == 0) return hasFile;
        var age = now - state.LastChecked;
        if (hasFile && (config.RefreshIntervalDays <= 0 || age?.TotalDays < config.RefreshIntervalDays))
            return true;
        if (!hasFile && state.NotFound && state.Source == source && age?.TotalDays < config.RetryNotFoundDays)
            return false;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        try
        {
            if (string.IsNullOrWhiteSpace(config.PlexToken))
            {
                _logger.LogWarning("Plex authentication token is missing");
                return hasFile;
            }

            foreach (var guid in ids.PlexGuids())
            {
                lock (_gate)
                {
                    if (DateTimeOffset.UtcNow < _retryAfter) return hasFile;
                }

                var url = await PlexProvider.FindAsync(_plex, guid, config.PlexToken, ct);
                if (url != null && await DownloadAsync(url)) return true;
            }

            _logger.LogInformation("No matching Plex theme found for {Ids}", ids);
            if (!hasFile) state.Source = source;
            state.LastChecked = now;
            state.NotFound = !hasFile;
        }
        catch (RetryException ex)
        {
            lock (_gate)
            {
                if (ex.Until > _retryAfter) _retryAfter = ex.Until;
            }

            _logger.LogWarning("Theme service retry limit ({Status}). Requests paused until {Until}", ex.StatusCode, ex.Until);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _logger.LogWarning("Invalid or expired Plex authentication token");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Theme request timed out");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException
            or KeyNotFoundException or FormatException or OverflowException)
        {
            _logger.LogWarning("Theme request failed ({Type}, HTTP {Status})", ex.GetType().Name, (ex as HttpRequestException)?.StatusCode);
        }

        return hasFile;

        async Task<bool> DownloadAsync(Uri url)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (hasFile && state.Source == source)
            {
                if (EntityTagHeaderValue.TryParse(state.ETag, out var etag))
                    request.Headers.IfNoneMatch.Add(etag);
                if (DateTimeOffset.TryParse(state.LastModified, CultureInfo.InvariantCulture, DateTimeStyles.None, out var modified))
                    request.Headers.IfModifiedSince = modified;
            }

            using var response = await _plex.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return false;
            if (response.StatusCode != HttpStatusCode.NotModified || !hasFile)
            {
                RequireSuccess(response);
                if (response.Content.Headers.ContentType?.MediaType is "text/html" or "application/json")
                    throw new HttpRequestException("Invalid audio response");

                await WriteAsync(path, response.Content, hasFile, ct);
                state.ETag = response.Headers.ETag?.ToString();
                state.LastModified = response.Content.Headers.LastModified?.ToString("R", CultureInfo.InvariantCulture);
            }

            state.Source = source;
            state.LastChecked = now;
            state.NotFound = false;
            return true;
        }
    }

    private static async Task WriteAsync(string path, HttpContent content, bool replace, CancellationToken ct)
    {
        const int maxBytes = 64 * 1024 * 1024;
        if (content.Headers.ContentLength is 0 or > maxBytes)
            throw new HttpRequestException("Invalid audio length");

        using var audio = await content.ReadAsStreamAsync(ct);
        var tmp = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
        var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true);
        try
        {
            await using (stream)
            {
                var buffer = new byte[81920];
                int count;
                while ((count = await audio.ReadAsync(buffer, ct)) != 0)
                {
                    if (stream.Length + count > maxBytes) throw new HttpRequestException("Theme too large");
                    await stream.WriteAsync(buffer.AsMemory(0, count), ct);
                }

                if (stream.Length == 0) throw new HttpRequestException("Empty theme");
            }

            ct.ThrowIfCancellationRequested();
            File.Move(tmp, path, overwrite: replace);
        }
        catch
        {
            File.Delete(tmp);
            throw;
        }
    }

    internal static void RequireSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        var retry = response.Headers.RetryAfter;
        if (retry != null || response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new RetryException(response.StatusCode, retry?.Date ?? DateTimeOffset.UtcNow.Add(retry?.Delta ?? TimeSpan.FromMinutes(1)));
        }

        // A signed audio URL can expire independently of the Plex token.
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new HttpRequestException("Audio request rejected");
        response.EnsureSuccessStatusCode();
    }

    private sealed class RetryException(HttpStatusCode status, DateTimeOffset until)
        : HttpRequestException("Retry later", null, status)
    {
        public DateTimeOffset Until { get; } = until;
    }
}
