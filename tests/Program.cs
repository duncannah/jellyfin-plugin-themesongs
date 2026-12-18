using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Jellyfin.Plugin.ThemeSongs.Configuration;
using Jellyfin.Plugin.ThemeSongs.Services;
using Microsoft.Extensions.Logging.Abstractions;

const string signed = "https://tvthemes.plexapp.com/abc.mp3?verify=a%2Bb%3D&expires=123";
var config = new PluginConfiguration { PlexToken = "fixture-token" };
var tmdb = new ThemeIds("1396", null, null);
var both = new ThemeIds("1396", "tt0903747", "81189");
var directory = Directory.CreateTempSubdirectory();
var path = Path.Combine(directory.FullName, "theme.mp3");
try
{
    var cache = new ThemeCache(directory.FullName);
    var legacy = Path.Combine(directory.FullName, "81189.mp3");
    File.WriteAllText(legacy, "legacy");
    File.WriteAllText(Path.Combine(directory.FullName, "state.json"),
        """{"81189":{"LastChecked":"2026-04-02T00:00:00Z","NotFound":false}}""");
    var owner = Guid.NewGuid();
    cache.GetState(owner);
    Require(cache.GetState(owner, both.Tvdb).Managed);
    cache.SaveState();
    cache = new ThemeCache(directory.FullName);
    Require(cache.GetThemePath(owner) == legacy);
    var other = Guid.NewGuid();
    Require(!cache.GetState(other, both.Tvdb).Managed);
    cache.Remove(other);
    Require(File.ReadAllText(legacy) == "legacy");
    cache.Remove(owner);
    Require(!File.Exists(legacy));

    foreach (var ids in new[] { tmdb, both })
    {
        var requests = new List<string>();
        using var downloader = Client(request =>
        {
            var uri = request.RequestUri!;
            requests.Add(uri.OriginalString);
            if (uri.Host == "metadata.provider.plex.tv")
            {
                Require(request.Headers.GetValues("X-Plex-Token").Single() == config.PlexToken);
                Require(request.Headers.Accept.Single().MediaType == "application/json");
                var guid = requests.Count == 1 ? "tmdb://1396" : "imdb://tt0903747";
                Require(uri.OriginalString == "https://metadata.provider.plex.tv/library/metadata/matches?type=2&guid=" + guid);
                return ids == both && requests.Count == 1 ? Missing() : Json(
                    new { MediaContainer = new { Metadata = new object[] { new { }, new { theme = signed } } } });
            }

            Require(uri.OriginalString == signed && !request.Headers.Contains("X-Plex-Token"));
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent("ID3fixture"u8.ToArray()) };
        });
        var state = new ThemeState();
        Require(await downloader.EnsureThemeAsync(config, ids, path, state, false, default));
        Require(requests.Count == (ids == both ? 3 : 2));
        Require(File.ReadAllText(path) == "ID3fixture");
        Require(!JsonSerializer.Serialize(state).Contains("verify"));
        File.Delete(path);
    }

    foreach (var status in new[] { 200, 401, 403, 429, 503, 302 })
    {
        var calls = 0;
        using var downloader = Client(_ =>
        {
            calls++;
            if (status == 200) return Missing();
            var response = new HttpResponseMessage((HttpStatusCode)status);
            if (status == 429) response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(2));
            return response;
        });
        var state = new ThemeState();
        for (var attempt = 0; attempt < 2; attempt++)
            Require(!await downloader.EnsureThemeAsync(config, both, path, state, false, default));
        Require(state.NotFound == (status == 200) && state.LastChecked.HasValue == state.NotFound);
        Require(calls == (status == 429 ? 1 : 2));
        Require(!File.Exists(path));
    }

    Console.WriteLine("PASS: legacy cache ownership, TMDB, IMDb fallback, signed audio, missing themes, authentication, rate limiting, redirects and server errors");
}
finally
{
    directory.Delete(true);
}

static HttpResponseMessage Missing() => Json(new { MediaContainer = new { Metadata = Array.Empty<object>() } });
static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value)) };
static ThemeDownloader Client(Func<HttpRequestMessage, HttpResponseMessage> respond)
    => new(NullLogger<ThemeDownloader>.Instance, new Fixture(respond));

static void Require(bool condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? expression = null)
{
    if (!condition) throw new Exception(expression);
}

sealed class Fixture(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(respond(request));
}
