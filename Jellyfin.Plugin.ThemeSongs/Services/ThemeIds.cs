using System.Collections.Generic;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.ThemeSongs.Services;

internal record ThemeIds(string? Tmdb, string? Imdb, string? Tvdb)
{
    public static ThemeIds From(Series series)
    {
        string? Read(MetadataProvider provider, string pattern)
        {
            var value = series.GetProviderId(provider);
            return value != null && Regex.IsMatch(value, pattern) ? value : null;
        }

        return new(Read(MetadataProvider.Tmdb, @"^[1-9][0-9]*\z"),
            Read(MetadataProvider.Imdb, @"^tt[0-9]+\z"),
            Read(MetadataProvider.Tvdb, @"^[1-9][0-9]*\z"));
    }

    public IEnumerable<string> PlexGuids()
    {
        if (Tmdb != null) yield return "tmdb://" + Tmdb;
        if (Imdb != null) yield return "imdb://" + Imdb;
    }
}
