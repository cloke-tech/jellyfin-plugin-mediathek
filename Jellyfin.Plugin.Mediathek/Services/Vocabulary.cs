using System.Text.Json;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediathek.Services;

/// <summary>Names of programmes, words and broadcasters seen in the film list; used for suggestions and typing errors.</summary>
public class Vocabulary
{
    private static readonly TimeSpan _lifetime = TimeSpan.FromHours(24);
    private readonly MediathekClient _client;
    private readonly ILogger<Vocabulary> _logger;
    private readonly string _file;
    private readonly Lock _lock = new();
    private Data _data = new();
    private Task? _loading;

    /// <summary>Initializes a new instance of the <see cref="Vocabulary"/> class.</summary>
    /// <param name="client">Film list.</param>
    /// <param name="paths">Application paths.</param>
    /// <param name="logger">Logger.</param>
    public Vocabulary(MediathekClient client, IApplicationPaths paths, ILogger<Vocabulary> logger)
    {
        _client = client;
        _logger = logger;
        _file = Path.Combine(paths.DataPath, "mediathek", "vocabulary.json");
        try
        {
            if (File.Exists(_file))
            {
                _data = JsonSerializer.Deserialize<Data>(File.ReadAllBytes(_file)) ?? new Data();
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            _logger.LogWarning(ex, "Wortliste nicht lesbar, sie wird neu angelegt");
        }
    }

    /// <summary>Gets the broadcasters, the busiest first.</summary>
    public IReadOnlyList<string> Channels => _data.Channels;

    /// <summary>Gets the programmes with several episodes, sorted by name.</summary>
    /// <param name="letter">First letter; "0" stands for everything that is not a letter.</param>
    /// <returns>The names.</returns>
    public IReadOnlyList<string> Topics(string letter)
        => [.. _data.Topics
            .Where(t => t.Count >= 2 && LetterOf(t.Folded) == letter)
            .OrderBy(t => t.Folded, StringComparer.Ordinal)
            .Select(t => t.Name)];

    private static string LetterOf(string folded) => folded.Length > 0 && folded[0] is >= 'a' and <= 'z' ? char.ToUpperInvariant(folded[0]).ToString() : "0";

    /// <summary>Starts loading when the list is missing or old.</summary>
    /// <returns>The running load, or a finished task.</returns>
    public Task RefreshAsync()
    {
        lock (_lock)
        {
            if (_data.Created > DateTime.UtcNow - _lifetime)
            {
                return Task.CompletedTask;
            }

            return _loading is { IsCompleted: false } ? _loading : _loading = Task.Run(LoadAsync);
        }
    }

    /// <summary>Suggests programmes.</summary>
    /// <param name="text">What has been typed so far.</param>
    /// <param name="limit">Most suggestions.</param>
    /// <returns>Names, best first.</returns>
    public IReadOnlyList<string> Suggest(string text, int limit)
    {
        var typed = Titles.Fold(text);
        if (typed.Length < 2)
        {
            return [];
        }

        return _data.Topics
            .Select(t => (Topic: t, Folded: " " + t.Folded))
            .Where(t => t.Folded.Contains(" " + typed, StringComparison.Ordinal))
            .OrderByDescending(t => (t.Folded.StartsWith(" " + typed, StringComparison.Ordinal) ? 1000 : 0) + Math.Min(t.Topic.Count, 500))
            .Select(t => t.Topic.Name)
            .Take(limit)
            .ToList();
    }

    /// <summary>Corrects words that occur nowhere in the list.</summary>
    /// <param name="text">The search text.</param>
    /// <returns>The corrected text, or null when there is nothing to correct.</returns>
    public string? Correct(string text)
    {
        var data = _data;
        var changed = false;
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < words.Length; i++)
        {
            var word = words[i].ToLowerInvariant();
            if (word.Length < 3 || word.Any(char.IsDigit) || data.Words.ContainsKey(word))
            {
                continue;
            }

            var folded = Titles.Fold(word);
            var reach = folded.Length >= 8 ? 2 : folded.Length >= 4 ? 1 : 0;
            var best = data.Words
                .Where(w => Math.Abs(w.Value.Folded.Length - folded.Length) <= reach)
                .Select(w => (Word: w.Key, w.Value.Count, Distance: Distance(folded, w.Value.Folded, reach)))
                .Where(w => w.Distance <= reach)
                .OrderBy(w => w.Distance)
                .ThenByDescending(w => w.Count)
                .FirstOrDefault();
            if (best.Word is not null && best.Word != word)
            {
                words[i] = best.Word;
                changed = true;
            }
        }

        return changed ? string.Join(' ', words) : null;
    }

    /// <summary>Edit distance in which swapped neighbours count as one error; gives up beyond a limit.</summary>
    private static int Distance(string a, string b, int limit)
    {
        int[] before = new int[b.Length + 1], last = new int[b.Length + 1], row = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            last[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            row[0] = i;
            var least = i;
            for (var j = 1; j <= b.Length; j++)
            {
                row[j] = Math.Min(Math.Min(row[j - 1], last[j]) + 1, last[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                {
                    row[j] = Math.Min(row[j], before[j - 2] + 1);
                }

                least = Math.Min(least, row[j]);
            }

            if (least > limit)
            {
                return limit + 1;
            }

            (before, last, row) = (last, row, before);
        }

        return last[b.Length];
    }

    private async Task LoadAsync()
    {
        try
        {
            // The newest entries show what is running, the longest ones add films and series.
            var topics = new Dictionary<string, Topic>(StringComparer.Ordinal);
            var words = new Dictionary<string, Word>(StringComparer.Ordinal);
            var channels = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var sort in new[] { "timestamp", "duration" })
            {
                for (var offset = 0; offset < MediathekClient.MaxOffset; offset += 2 * MediathekClient.PageSize)
                {
                    var query = new ListQuery(string.Empty, [], [], sort);
                    var pages = await Task.WhenAll(_client.QueryAsync(query, offset, CancellationToken.None), _client.QueryAsync(query, offset + MediathekClient.PageSize, CancellationToken.None)).ConfigureAwait(false);
                    foreach (var item in pages.SelectMany(p => p.Items))
                    {
                        if (sort == "timestamp")
                        {
                            channels[item.Channel] = channels.GetValueOrDefault(item.Channel) + 1;
                        }

                        if (item.Topic.Length is > 1 and < 70)
                        {
                            var folded = Titles.Fold(item.Topic);
                            if (!topics.TryGetValue(folded, out var topic))
                            {
                                topics[folded] = topic = new Topic { Name = item.Topic, Folded = folded };
                            }

                            topic.Count++;
                        }

                        foreach (var word in (item.Topic + " " + item.Title).ToLowerInvariant().Split([.. " .,;:!?\"'()[]/|–-„“”…&+*#"], StringSplitOptions.RemoveEmptyEntries).Distinct())
                        {
                            if (word.Length is < 3 or > 40 || word.Any(char.IsDigit))
                            {
                                continue;
                            }

                            if (!words.TryGetValue(word, out var entry))
                            {
                                words[word] = entry = new Word { Folded = Titles.Fold(word) };
                            }

                            entry.Count++;
                        }
                    }
                }
            }

            // Smaller broadcasters hardly show up among the newest entries of all; ask for each one's own programmes.
            foreach (var channel in channels.Keys.Where(c => !c.StartsWith("ARTE.", StringComparison.Ordinal) || c == "ARTE.DE").ToList())
            {
                for (var offset = 0; offset < 4 * MediathekClient.PageSize; offset += MediathekClient.PageSize)
                {
                    var page = await _client.QueryAsync(new ListQuery(string.Empty, [], [channel], "timestamp"), offset, CancellationToken.None).ConfigureAwait(false);
                    foreach (var item in page.Items.Where(i => i.Channel == channel && i.Topic.Length is > 1 and < 70))
                    {
                        var folded = Titles.Fold(item.Topic);
                        if (!topics.TryGetValue(folded, out var topic))
                        {
                            topics[folded] = topic = new Topic { Name = item.Topic, Folded = folded };
                        }

                        topic.Count++;
                    }

                    if (page.Rows < MediathekClient.PageSize)
                    {
                        break;
                    }
                }
            }

            var data = new Data
            {
                Created = DateTime.UtcNow,
                Topics = [.. topics.Values.Where(t => t.Folded.Length > 0)],
                Words = words,
                Channels = [.. channels.OrderByDescending(c => c.Value).Select(c => c.Key)]
            };
            _data = data;
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            await File.WriteAllBytesAsync(_file + ".tmp", JsonSerializer.SerializeToUtf8Bytes(data)).ConfigureAwait(false);
            File.Move(_file + ".tmp", _file, true);
            _logger.LogInformation("Mediathek-Wortliste: {Topics} Sendungen, {Words} Wörter", data.Topics.Count, data.Words.Count);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Mediathek-Wortliste nicht geladen: {Reason}", ex.Message);
        }
    }

    /// <summary>What is kept on disk.</summary>
    internal class Data
    {
        /// <summary>Gets or sets the time of loading.</summary>
        public DateTime Created { get; set; }

        /// <summary>Gets or sets the programmes.</summary>
        public List<Topic> Topics { get; set; } = [];

        /// <summary>Gets or sets the words.</summary>
        public Dictionary<string, Word> Words { get; set; } = [];

        /// <summary>Gets or sets the broadcasters.</summary>
        public List<string> Channels { get; set; } = [];
    }

    /// <summary>A programme.</summary>
    internal class Topic
    {
        /// <summary>Gets or sets the name.</summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>Gets or sets the folded name.</summary>
        public string Folded { get; set; } = string.Empty;

        /// <summary>Gets or sets how often it occurs.</summary>
        public int Count { get; set; }
    }

    /// <summary>A word.</summary>
    internal class Word
    {
        /// <summary>Gets or sets the folded word.</summary>
        public string Folded { get; set; } = string.Empty;

        /// <summary>Gets or sets how often it occurs.</summary>
        public int Count { get; set; }
    }
}
