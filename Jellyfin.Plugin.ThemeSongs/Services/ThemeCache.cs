using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using MediaBrowser.Controller;

namespace Jellyfin.Plugin.ThemeSongs.Services;

public class ThemeCache
{
    private readonly string _directory;
    private readonly string _stateFile;
    private readonly Lazy<Dictionary<string, ThemeState>> _entries;

    public ThemeCache(IServerApplicationPaths paths)
        : this(Path.Combine(paths.DataPath, "themesongs"))
    {
    }

    internal ThemeCache(string directory)
    {
        _directory = directory;
        _stateFile = Path.Combine(_directory, "state.json");
        _entries = new(LoadState);
    }

    // Only the manager changes the index, before or after its parallel download pass.
    public IEnumerable<Guid> Owners => _entries.Value.Keys
        .Where(key => Guid.TryParseExact(key, "N", out _)).Select(Guid.Parse).ToArray();

    public ThemeState GetState(Guid id, string? tvdb = null)
    {
        var entries = _entries.Value;
        var key = id.ToString("N");
        entries.TryGetValue(key, out var state);
        // The add event can precede metadata import. Claim a tracked legacy
        // file when its ID becomes available, retaining the Jellyfin audio ID.
        if (state?.Managed != true && state?.LegacyId == null
            && long.TryParse(tvdb, NumberStyles.None, CultureInfo.InvariantCulture, out var legacyId)
            && legacyId > 0 && entries.Remove(legacyId.ToString(CultureInfo.InvariantCulture), out var legacy)
            && !legacy.NotFound && legacy.LastChecked.HasValue)
        {
            legacy.LegacyId = legacyId;
            legacy.Managed = true;
            entries[key] = legacy;
            return legacy;
        }

        if (state == null) entries[key] = state = new ThemeState();
        return state;
    }

    public string GetThemePath(Guid id)
    {
        var name = GetState(id).LegacyId?.ToString(CultureInfo.InvariantCulture) ?? id.ToString("N");
        return Path.Combine(_directory, name + ".mp3");
    }

    public void Remove(Guid id)
    {
        if (GetState(id).Managed)
        {
            File.Delete(GetThemePath(id));
        }

        _entries.Value.Remove(id.ToString("N"));
    }

    public void EnsureCacheDirectory() => Directory.CreateDirectory(_directory);

    public void SaveState()
    {
        var state = _entries.Value;
        EnsureCacheDirectory();
        var tmp = Path.Combine(_directory, Path.GetRandomFileName());
        using (var stream = File.Open(tmp, FileMode.CreateNew, FileAccess.Write))
        {
            JsonSerializer.Serialize(stream, state);
        }

        File.Move(tmp, _stateFile, overwrite: true);
    }

    private Dictionary<string, ThemeState> LoadState()
    {
        try
        {
            using var stream = File.OpenRead(_stateFile);
            var entries = JsonSerializer.Deserialize<Dictionary<string, ThemeState>>(stream)
                ?? throw new InvalidDataException("Empty theme index");
            var legacyIds = new HashSet<long>();
            foreach (var (key, entry) in entries)
            {
                if (entry == null || entry.LegacyId is <= 0 || (entry.Managed && entry.NotFound))
                {
                    throw new InvalidDataException("Invalid theme state");
                }

                if (!Guid.TryParseExact(key, "N", out _))
                {
                    if (!long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var oldId)
                        || oldId <= 0 || entry.LegacyId != null || !legacyIds.Add(oldId))
                    {
                        throw new InvalidDataException("Invalid legacy theme ID");
                    }
                }
                else if (entry.LegacyId is long legacy && !legacyIds.Add(legacy))
                {
                    throw new InvalidDataException("Duplicate legacy theme ID");
                }
            }

            return entries;
        }
        catch (FileNotFoundException)
        {
            return new();
        }
        catch (DirectoryNotFoundException)
        {
            return new();
        }
    }
}
