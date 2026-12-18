using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.ThemeSongs.Services;

internal static class PlexProvider
{
    private const string Matches = "https://metadata.provider.plex.tv/library/metadata/matches?type=2&guid=";

    public static async Task<Uri?> FindAsync(HttpClient client, string guid, string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Matches + guid);
        request.Headers.Add("X-Plex-Token", token);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new HttpRequestException("Invalid or expired Plex token", null, response.StatusCode);
        }

        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return null;
        ThemeDownloader.RequireSuccess(response);
        await response.Content.LoadIntoBufferAsync(2 * 1024 * 1024, ct);
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        var container = json.RootElement.GetProperty("MediaContainer");
        if (!container.TryGetProperty("Metadata", out var matches))
        {
            if (container.TryGetProperty("size", out var size) && size.GetInt32() == 0) return null;
            throw new JsonException();
        }

        foreach (var match in matches.EnumerateArray())
        {
            if (!match.TryGetProperty("theme", out var theme) || string.IsNullOrWhiteSpace(theme.GetString())) continue;
            if (!Uri.TryCreate(theme.GetString(), UriKind.Absolute, out var uri)
                || uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0
                || !(uri.Host.EndsWith(".plex.tv", StringComparison.OrdinalIgnoreCase)
                    || uri.Host.EndsWith(".plexapp.com", StringComparison.OrdinalIgnoreCase)))
            {
                throw new JsonException("Invalid Plex theme URL");
            }

            return uri;
        }

        return null;
    }
}
