using Jellyfin.Plugin.ThemeSongs.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.ThemeSongs;

/// <summary>
/// Registers the plugin services with the server's dependency injection container.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<ThemeCache>();
        serviceCollection.AddSingleton<ThemeDownloader>();
        serviceCollection.AddSingleton<ThemeManager>();
        serviceCollection.AddHostedService<ThemeSongsEventListener>();
    }
}
