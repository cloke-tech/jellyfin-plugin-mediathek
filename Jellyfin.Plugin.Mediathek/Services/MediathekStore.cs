using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediathek.Services;

/// <summary>Keeps known entries on disk so that published items still play after a restart.</summary>
public partial class MediathekStore
{
    private const int MaxRecent = 300;
    private const int MaxFolders = 100;
    private readonly ConcurrentDictionary<string, MediathekItem> _items = new(StringComparer.Ordinal);
    private readonly string _folder;
    private readonly string _recentFile;
    private readonly List<string> _recent;
    private readonly string _foldersFile;
    private readonly List<FoundFolder> _folders;
    private readonly Lock _lock = new();
    private readonly ILogger<MediathekStore> _logger;
    private long _version = DateTime.UtcNow.Ticks;

    /// <summary>Initializes a new instance of the <see cref="MediathekStore"/> class.</summary>
    /// <param name="paths">Application paths.</param>
    /// <param name="logger">Logger.</param>
    public MediathekStore(IApplicationPaths paths, ILogger<MediathekStore> logger)
    {
        _logger = logger;
        _folder = Path.Combine(paths.DataPath, "mediathek", "items");
        _recentFile = Path.Combine(paths.DataPath, "mediathek", "found.json");
        Directory.CreateDirectory(_folder);
        _recent = Read<List<string>>(_recentFile) ?? [];
        _foldersFile = Path.Combine(paths.DataPath, "mediathek", "folders.json");
        _folders = Read<List<FoundFolder>>(_foldersFile) ?? [];
        foreach (var file in new DirectoryInfo(_folder).EnumerateFiles("*.json"))
        {
            if (file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-180) && !_recent.Contains(Path.GetFileNameWithoutExtension(file.Name)))
            {
                file.Delete();
            }
        }
    }

    /// <summary>Gets a value that changes whenever published listings have to be rebuilt.</summary>
    public string Version => Interlocked.Read(ref _version).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Invalidates the published listings.</summary>
    public void Bump() => Interlocked.Increment(ref _version);

    /// <summary>Gets an entry.</summary>
    /// <param name="key">The key.</param>
    /// <returns>The entry, or null.</returns>
    public MediathekItem? Get(string key)
    {
        if (!KeyRegex().IsMatch(key))
        {
            return null;
        }

        if (_items.TryGetValue(key, out var item))
        {
            return item;
        }

        item = Read<MediathekItem>(FileOf(key));
        if (item?.Image?.Contains("zdf_logo", StringComparison.Ordinal) == true)
        {
            item.Image = null; // kept by an older version
        }

        return item is null ? null : _items.GetOrAdd(key, item);
    }

    /// <summary>Returns the known instance for a freshly listed entry, updating its listing data.</summary>
    /// <param name="fresh">The entry.</param>
    /// <returns>The shared instance.</returns>
    public MediathekItem Merge(MediathekItem fresh)
    {
        if (_items.Count > 20000)
        {
            _items.Clear();
        }

        var known = Get(fresh.Key);
        if (known is null)
        {
            return _items.GetOrAdd(fresh.Key, fresh);
        }

        known.UrlVideo = fresh.UrlVideo;
        known.UrlHd = fresh.UrlHd;
        known.UrlLow = fresh.UrlLow;
        known.Description = fresh.Description;
        known.HasSubtitles = fresh.HasSubtitles;
        known.Archived &= fresh.Archived;
        return known;
    }

    /// <summary>Writes an entry to disk.</summary>
    /// <param name="item">The entry.</param>
    public void Save(MediathekItem item)
    {
        _items[item.Key] = item;
        Write(FileOf(item.Key), item);
    }

    /// <summary>Gets the most recently found entries, newest first.</summary>
    /// <returns>The entries.</returns>
    public IReadOnlyList<MediathekItem> Recent()
    {
        string[] keys;
        lock (_lock)
        {
            keys = [.. _recent];
        }

        return keys.Select(Get).OfType<MediathekItem>().ToArray();
    }

    /// <summary>Gets the folders found most recently, newest first.</summary>
    /// <returns>The folders.</returns>
    public IReadOnlyList<FoundFolder> RecentFolders()
    {
        lock (_lock)
        {
            return [.. _folders];
        }
    }

    /// <summary>Puts entries and folders at the top of the recent list.</summary>
    /// <param name="items">The entries.</param>
    /// <param name="folders">The folders.</param>
    public void AddRecent(IReadOnlyCollection<MediathekItem> items, IReadOnlyCollection<FoundFolder> folders)
    {
        foreach (var item in items)
        {
            Save(item);
        }

        lock (_lock)
        {
            var keys = items.Select(i => i.Key).ToHashSet(StringComparer.Ordinal);
            var editions = items.SelectMany(i => i.Versions).Where(k => !keys.Contains(k)).ToHashSet(StringComparer.Ordinal);
            _recent.RemoveAll(k => keys.Contains(k) || editions.Contains(k));
            _recent.InsertRange(0, keys);
            if (_recent.Count > MaxRecent)
            {
                _recent.RemoveRange(MaxRecent, _recent.Count - MaxRecent);
            }

            Write(_recentFile, _recent);
            if (folders.Count > 0)
            {
                var ids = folders.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
                _folders.RemoveAll(f => ids.Contains(f.Id));
                _folders.InsertRange(0, folders);
                var most = Math.Max(MaxFolders, folders.Count);
                if (_folders.Count > most)
                {
                    _folders.RemoveRange(most, _folders.Count - most);
                }

                Write(_foldersFile, _folders);
            }
        }

        Bump();
    }

    [GeneratedRegex("^[0-9a-f]{20}$")]
    private static partial Regex KeyRegex();

    private string FileOf(string key) => Path.Combine(_folder, key + ".json");

    private T? Read<T>(string path)
        where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllBytes(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            _logger.LogWarning(ex, "Kann {Path} nicht lesen", path);
            return null;
        }
    }

    private void Write<T>(string path, T value)
    {
        try
        {
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(value));
            File.Move(temp, path, true);
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Kann {Path} nicht schreiben", path);
        }
    }
}
