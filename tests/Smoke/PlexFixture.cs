using System.Net;
using Jellyfin.Plugin.ThemeSongs.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ThemeSongs;

// Only the disposable smoke build substitutes the HTTP transport.
public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost host)
    {
        services.AddSingleton<ThemeCache>();
        services.AddSingleton(sp => new ThemeDownloader(
            sp.GetRequiredService<ILogger<ThemeDownloader>>(), new PlexFixture()));
        services.AddSingleton<ThemeManager>();
        services.AddHostedService<ThemeSongsEventListener>();
    }
}

internal sealed class PlexFixture : HttpMessageHandler
{
    private readonly string _root = Environment.GetEnvironmentVariable("THEME_FIXTURE")
        ?? throw new InvalidOperationException("Run the smoke test through smoke-jellyfin12.py");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri!.Host == "metadata.provider.plex.tv")
        {
            var status = int.Parse(await File.ReadAllTextAsync(Path.Combine(_root, "status"), ct));
            await File.AppendAllTextAsync(Path.Combine(_root, "requests"), status + "\n", ct);
            if (request.Headers.GetValues("X-Plex-Token").Single() != "fixture-token")
                return new(HttpStatusCode.Unauthorized);
            return new((HttpStatusCode)status)
            {
                Content = new StringContent("""{"MediaContainer":{"Metadata":[{"theme":"https://tvthemes.plexapp.com/12345.mp3?verify=fixture"}]}}""")
            };
        }

        if (request.RequestUri.Host != "tvthemes.plexapp.com" || request.Headers.Contains("X-Plex-Token"))
            throw new InvalidOperationException("Unexpected audio request");
        return new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(await File.ReadAllBytesAsync(Path.Combine(_root, "12345.mp3"), ct))
        };
    }
}
