using System.Collections.Concurrent;
using System.Text.Json;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediathek.Services;

/// <summary>Remembers which programmes exist in 4K, because asking the broadcaster again and again is slow and unwelcome.</summary>
public class UhdIndex
{
    /// <summary>Programmes found in 4K in December 2026; a first hint until the list has grown on its own.</summary>
    private static readonly string[] _first = ["Das Traumschiff", "Ludwig - Mörderische Rätsel", "KRANK BERLIN", "Take the Money and Run", "Der Herr der Ringe: Die Ringe der Macht", "The Tourist", "Dr. Nice"];

    private readonly ConcurrentDictionary<string, Answer> _answers;
    private readonly ConcurrentDictionary<string, bool> _topics;
    private readonly string _file;
    private readonly Lock _lock = new();
    private readonly ILogger<UhdIndex> _logger;
    private bool _changed;

    /// <summary>Initializes a new instance of the <see cref="UhdIndex"/> class.</summary>
    /// <param name="paths">Application paths.</param>
    /// <param name="logger">Logger.</param>
    public UhdIndex(IApplicationPaths paths, ILogger<UhdIndex> logger)
    {
        _logger = logger;
        _file = Path.Combine(paths.DataPath, "mediathek", "uhd.json");
        Dictionary<string, Answer>? known = null;
        try
        {
            known = File.Exists(_file) ? JsonSerializer.Deserialize<Dictionary<string, Answer>>(File.ReadAllBytes(_file)) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            _logger.LogWarning(ex, "4K-Liste nicht lesbar, sie wird neu angelegt");
        }

        _answers = new(known ?? [], StringComparer.Ordinal);
        _topics = new(_answers.Values.Where(a => a.Uhd).Select(a => a.Topic).Concat(_first).Distinct().Select(t => KeyValuePair.Create(t, true)), StringComparer.Ordinal);
    }

    /// <summary>Gets what is known about an entry.</summary>
    /// <param name="item">The entry.</param>
    /// <returns>Whether it exists in 4K, or null when unknown.</returns>
    public bool? Get(MediathekItem item)
        => _answers.TryGetValue(item.Key, out var a) && (a.Uhd || a.At > DateTime.UtcNow.AddDays(-14)) ? a.Uhd : null; // 4K sometimes follows later

    /// <summary>Whether other episodes of the programme exist in 4K.</summary>
    /// <param name="item">The entry.</param>
    /// <returns>True when 4K is likely.</returns>
    public bool IsLikely(MediathekItem item) => _topics.ContainsKey(item.Topic);

    /// <summary>Notes an answer.</summary>
    /// <param name="item">The entry.</param>
    /// <param name="uhd">Whether it exists in 4K.</param>
    public void Set(MediathekItem item, bool uhd)
    {
        _answers[item.Key] = new Answer(uhd, uhd ? item.Topic : string.Empty, DateTime.UtcNow);
        if (uhd)
        {
            _topics[item.Topic] = true;
        }

        _changed = true;
    }

    /// <summary>Writes new answers to disk.</summary>
    public void Save()
    {
        lock (_lock)
        {
            if (!_changed)
            {
                return;
            }

            _changed = false;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                File.WriteAllBytes(_file + ".tmp", JsonSerializer.SerializeToUtf8Bytes(_answers.Where(a => a.Value.Uhd || a.Value.At > DateTime.UtcNow.AddDays(-14)).ToDictionary()));
                File.Move(_file + ".tmp", _file, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "4K-Liste nicht gespeichert");
            }
        }
    }

    /// <summary>An answer of the broadcaster.</summary>
    /// <param name="Uhd">Whether 4K exists.</param>
    /// <param name="Topic">The programme, when it does.</param>
    /// <param name="At">When it was asked.</param>
    public record Answer(bool Uhd, string Topic, DateTime At);
}
