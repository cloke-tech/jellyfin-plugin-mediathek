using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Mediathek.Services;

/// <summary>Everything a visitor can ask for.</summary>
public record SearchRequest
{
    /// <summary>As many programmes as the film list hands out for one question.</summary>
    public const int All = MediathekClient.MaxOffset;

    /// <summary>Gets the search text.</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>Gets the exact programme name, when only its episodes are wanted.</summary>
    public string Topic { get; init; } = string.Empty;

    /// <summary>Gets the broadcasters; empty for all.</summary>
    public IReadOnlyList<string> Channels { get; init; } = [];

    /// <summary>Gets the minimum length in minutes.</summary>
    public int MinMinutes { get; init; }

    /// <summary>Gets the maximum length in minutes, 0 for any.</summary>
    public int MaxMinutes { get; init; }

    /// <summary>Gets the greatest age in days, 0 for any.</summary>
    public int Days { get; init; }

    /// <summary>Gets the order: relevance, new, old, long or short.</summary>
    public string Sort { get; init; } = "relevance";

    /// <summary>Gets a value indicating whether only programmes in 4K are wanted.</summary>
    public bool Uhd { get; init; }

    /// <summary>Gets the edition a programme must have: ad, sign, original, subtitles or empty.</summary>
    public string Edition { get; init; } = string.Empty;

    /// <summary>Gets the position to continue at.</summary>
    public int Offset { get; init; }

    /// <summary>Gets the number of programmes per page.</summary>
    public int Limit { get; init; } = 24;
}

/// <summary>A page of programmes.</summary>
/// <param name="Groups">The programmes.</param>
/// <param name="Total">Programmes found so far.</param>
/// <param name="Complete">False when more may exist than <paramref name="Total"/>.</param>
/// <param name="Next">Position of the next page, or null at the end.</param>
/// <param name="Corrected">The text that was searched instead, or null.</param>
/// <param name="Suggestion">A text that may have been meant, or null.</param>
/// <param name="InDescription">Whether the text was only found in descriptions.</param>
public record SearchResults(IReadOnlyList<MediathekGroup> Groups, int Total, bool Complete, int? Next, string? Corrected, string? Suggestion, bool InDescription);

/// <summary>Searches the film list. It filters, ranks and groups here, because the film list matches broadcasters only
/// roughly and knows neither editions nor 4K.</summary>
public partial class SearchService
{
    private const int MaxRelevant = MediathekClient.MaxOffset;
    private static readonly TimeSpan _lifetime = TimeSpan.FromMinutes(10);
    private static readonly string[] _names = ["title", "topic"];
    private static readonly string[] _everything = ["title", "topic", "description"];
    private readonly MediathekClient _client;
    private readonly MediathekStore _store;
    private readonly StreamResolver _resolver;
    private readonly Vocabulary _vocabulary;
    private readonly UhdIndex _uhd;
    private readonly Dictionary<string, (DateTime Created, Pool Pool)> _pools = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    /// <summary>Initializes a new instance of the <see cref="SearchService"/> class.</summary>
    /// <param name="client">Film list.</param>
    /// <param name="store">Entry store.</param>
    /// <param name="resolver">Stream resolver.</param>
    /// <param name="vocabulary">Known words.</param>
    /// <param name="uhd">What is known about 4K.</param>
    public SearchService(MediathekClient client, MediathekStore store, StreamResolver resolver, Vocabulary vocabulary, UhdIndex uhd)
    {
        _client = client;
        _store = store;
        _resolver = resolver;
        _vocabulary = vocabulary;
        _uhd = uhd;
    }

    /// <summary>Searches.</summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A page of programmes.</returns>
    public async Task<SearchResults> SearchAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        // Titles carry season and episode as "(S01/E03)", people type "Staffel 1 Folge 3" or "S01E03".
        var coded = Coded(request.Text);
        if (coded != request.Text)
        {
            var exact = await FindAsync(request with { Text = coded }, cancellationToken).ConfigureAwait(false);
            if (exact.Groups.Count > 0 || request.Offset > 0)
            {
                return exact;
            }

            var plain = SeasonRegex().Replace(request.Text, " ").Trim();
            request = plain.Length > 0 ? request with { Text = plain } : request;
        }

        return await FindAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes season and episode the way titles do.</summary>
    /// <param name="text">The text typed.</param>
    /// <returns>The text with codes such as S01 E03.</returns>
    public static string Coded(string text)
        => SeasonRegex().Replace(text, m => string.Create(CultureInfo.InvariantCulture, $" S{int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture):00}")
            + (m.Groups[2].Success ? string.Create(CultureInfo.InvariantCulture, $" E{int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture):00} ") : " "));

    private async Task<SearchResults> FindAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        var words = UhdRegex().Replace(request.Text, " ");
        request = request with
        {
            Uhd = request.Uhd || (words != request.Text && words.Trim().Length > 0),
            Text = string.Join(' ', (words.Trim().Length > 0 ? words : request.Text).Split([.. " \t\r\n\"„“”()[]"], StringSplitOptions.RemoveEmptyEntries)),
            Channels = [.. request.Channels.Where(c => c.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            Offset = Math.Max(0, request.Offset),
            Limit = Math.Clamp(request.Limit, 1, SearchRequest.All)
        };
        if (request.Uhd)
        {
            // Only ZDF and its sister channels publish 4K so far.
            var family = request.Channels.Count == 0 ? ["ZDF", "ZDF-tivi", "ZDFinfo", "ZDFneo"] : request.Channels.Where(c => c.StartsWith("ZDF", StringComparison.Ordinal)).ToArray();
            if (family.Length == 0)
            {
                return new SearchResults([], 0, true, null, null, null, false);
            }

            request = request with { Channels = family, MinMinutes = Math.Max(request.MinMinutes, request.MaxMinutes is > 0 and < 10 ? 0 : 10) };
        }

        var pool = GetPool(request);
        if (request.Uhd)
        {
            var (some, at, count) = await FindUhdAsync(pool, request, cancellationToken).ConfigureAwait(false);
            return new SearchResults([.. some.Select(Publish)], count, true, at < count ? at : null, pool.Corrected, pool.Suggestion, pool.InDescription);
        }

        var end = request.Offset + request.Limit;
        await pool.FillAsync(end + 1, cancellationToken).ConfigureAwait(false);
        var groups = pool.Groups;
        var page = groups.Skip(request.Offset).Take(request.Limit).ToList();
        page = [.. page.Select(Publish)];
        return new SearchResults(page, groups.Count, pool.Done && !pool.Cut, end < groups.Count || !pool.Done ? end : null, pool.Corrected, pool.Suggestion, pool.InDescription);
    }

    private Pool GetPool(SearchRequest r)
    {
        var key = string.Join('|', r.Text.ToLowerInvariant(), r.Topic, string.Join(',', r.Channels), r.MinMinutes, r.MaxMinutes, r.Days, r.Sort, r.Edition);
        lock (_lock)
        {
            foreach (var old in _pools.Where(p => p.Value.Created < DateTime.UtcNow - _lifetime).Select(p => p.Key).ToList())
            {
                _pools.Remove(old);
            }

            if (_pools.TryGetValue(key, out var known))
            {
                return known.Pool;
            }

            if (_pools.Count >= 16)
            {
                _pools.Remove(_pools.MinBy(p => p.Value.Created).Key);
            }

            var pool = new Pool(this, r);
            _pools[key] = (DateTime.UtcNow, pool);
            return pool;
        }
    }

    /// <summary>Hands the entries to the store, so that they can be opened, played and downloaded.</summary>
    private MediathekGroup Publish(MediathekGroup group)
    {
        var published = new MediathekGroup();
        published.Items.AddRange(group.Items.Select(_store.Merge));
        published.Main.Versions = [.. published.Items.Skip(1).Select(i => i.Key)];
        return published;
    }

    /// <summary>Goes through the programmes, those most likely in 4K first, until a page is full or time is up.</summary>
    private async Task<(List<MediathekGroup> Page, int End, int Total)> FindUhdAsync(Pool pool, SearchRequest request, CancellationToken ct)
    {
        const int Step = 6;
        var order = await pool.UhdOrderAsync(_uhd, ct).ConfigureAwait(false);
        var found = new List<MediathekGroup>();
        var at = request.Offset;
        var until = DateTime.UtcNow.AddSeconds(5);
        while (at < order.Count && found.Count < request.Limit && DateTime.UtcNow < until)
        {
            var some = order.Skip(at).Take(Step).ToList();
            var answers = await Task.WhenAll(some.Select(g => _resolver.HasUhdAsync(g.Main, ct))).ConfigureAwait(false);
            found.AddRange(some.Where((_, i) => answers[i] == true));
            at += some.Count;
            if (Array.Exists(answers, a => a is null))
            {
                break; // the broadcaster needs a rest
            }
        }

        _uhd.Save();
        return (found, at, order.Count);
    }

    [GeneratedRegex(@"\b(?:staffel\s*|s)(\d{1,2})(?:[\s,/]*(?:folge\s*|episode\s*|e)(\d{1,3}))?\b", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonRegex();

    [GeneratedRegex(@"(?<!\w)(?:4k|uhd|ultra ?hd)(?!\w)", RegexOptions.IgnoreCase)]
    private static partial Regex UhdRegex();

    [GeneratedRegex(@"\b(?:trailer|teaser|vorschau|ausschnitt|clip|making.of|outtakes?|kurzversion|sendungsausschnitt)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ExtraRegex();

    /// <summary>The hits of one search, loaded as far as needed.</summary>
    private sealed class Pool
    {
        private readonly SearchService _owner;
        private readonly SearchRequest _request;
        private readonly SemaphoreSlim _busy = new(1);
        private readonly List<MediathekItem> _items = [];
        private readonly HashSet<string> _keys = new(StringComparer.Ordinal);
        private readonly long _oldest;
        private int _offset;
        private IReadOnlyList<MediathekGroup>? _uhdOrder;

        public Pool(SearchService owner, SearchRequest request)
        {
            _owner = owner;
            _request = request;
            _oldest = request.Days > 0 ? DateTimeOffset.UtcNow.AddDays(-request.Days).ToUnixTimeSeconds() : 0;
        }

        /// <summary>Gets the programmes loaded so far. The list is replaced, never changed.</summary>
        public IReadOnlyList<MediathekGroup> Groups { get; private set; } = [];

        public bool Done { get; private set; }

        /// <summary>Gets a value indicating whether the film list had more than could be read.</summary>
        public bool Cut { get; private set; }

        public string? Corrected { get; private set; }

        public string? Suggestion { get; private set; }

        public bool InDescription { get; private set; }

        /// <summary>The programmes to be checked for 4K. The order is fixed on first use, so that positions stay valid.</summary>
        public async Task<IReadOnlyList<MediathekGroup>> UhdOrderAsync(UhdIndex index, CancellationToken ct)
        {
            await FillAsync(MediathekClient.PageSize, ct).ConfigureAwait(false);
            lock (_keys)
            {
                return _uhdOrder ??= [.. Groups.Where(g => index.Get(g.Main) != false).OrderBy(g => index.Get(g.Main) == true ? 0 : index.IsLikely(g.Main) ? 1 : 2)];
            }
        }

        /// <summary>Loads until enough programmes are there or the list ends.</summary>
        public async Task FillAsync(int wanted, CancellationToken ct)
        {
            if (Done || Groups.Count >= wanted)
            {
                return;
            }

            await _busy.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_request.Text.Length > 0 || _request.Topic.Length > 0)
                {
                    if (!Done)
                    {
                        await SearchAsync(ct).ConfigureAwait(false);
                    }

                    return;
                }

                // Without a text the film list already delivers the right order, except for the longest entries of some days.
                var resort = _oldest > 0 && _request.Sort is not ("new" or "relevance");
                while (!Done && (resort || Groups.Count < wanted))
                {
                    await BrowseAsync(resort, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                _busy.Release();
            }
        }

        private async Task BrowseAsync(bool resort, CancellationToken ct)
        {
            var (by, ascending) = resort ? ("timestamp", false) : _request.Sort switch
            {
                "old" => ("timestamp", true),
                "long" => ("duration", false),
                "short" => ("duration", true),
                _ => ("timestamp", false)
            };
            var page = await _owner._client.QueryAsync(Query(string.Empty, [], by, ascending), _offset, ct).ConfigureAwait(false);
            _offset += MediathekClient.PageSize;
            var past = _oldest > 0 && by == "timestamp" && !ascending && page.Items.Count > 0 && page.Items[^1].Timestamp < _oldest;
            var end = past || page.Rows < MediathekClient.PageSize || _offset >= page.Total;
            Cut = !end && _offset >= MediathekClient.MaxOffset;
            Add(page.Items);
            Groups = Filtered(Titles.Group(resort ? Sorted(_items) : _items));
            Done = end || Cut;
        }

        private async Task SearchAsync(CancellationToken ct)
        {
            if (_request.Topic.Length > 0)
            {
                await ReadAsync(_request.Topic, ["topic"], ct).ConfigureAwait(false);
                if (Cut)
                {
                    // Too many programmes have the name in theirs. The best matches and the other end of the list hold more of this one.
                    await ReadAsync(_request.Topic, ["topic"], ct, false).ConfigureAwait(false);
                    await ReadAsync(_request.Topic, ["topic"], ct, true, true).ConfigureAwait(false);
                    Cut = true;
                }

                var topic = Titles.Fold(_request.Topic);
                _items.RemoveAll(i => Titles.Fold(i.Topic) != topic);
            }
            else
            {
                var text = _request.Text;
                await ReadAsync(text, _names, ct).ConfigureAwait(false);
                if (_items.Count < 5)
                {
                    await _owner._vocabulary.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(8), ct).ContinueWith(_ => { }, ct, TaskContinuationOptions.None, TaskScheduler.Default).ConfigureAwait(false);
                    var other = _owner._vocabulary.Correct(text);
                    if (other is not null && _items.Count > 0)
                    {
                        Suggestion = other;
                    }
                    else if (other is not null)
                    {
                        await ReadAsync(other, _names, ct).ConfigureAwait(false);
                        if (_items.Count == 0)
                        {
                            await ReadAsync(other, _everything, ct).ConfigureAwait(false);
                            InDescription = _items.Count > 0;
                        }

                        Corrected = _items.Count > 0 ? text = other : null;
                    }

                    if (_items.Count < 5)
                    {
                        // Few hits by name: also list programmes that mention the text.
                        var named = _items.Count;
                        await ReadAsync(text, _everything, ct).ConfigureAwait(false);
                        InDescription |= named == 0 && _items.Count > 0;
                    }
                }

                if (_request.Sort == "relevance")
                {
                    // Programmes that only mention the text follow after those named like it.
                    await ReadAsync(text, _everything, ct).ConfigureAwait(false);
                    var score = Scores(text);
                    var ranked = _items.OrderByDescending(i => score[i.Key]).ThenByDescending(i => i.Timestamp).ToList();
                    Groups = Filtered(Titles.Group(ranked));
                    Done = true;
                    return;
                }
            }

            Groups = Filtered(Titles.Group(Sorted(_items)));
            Done = true;
        }

        /// <summary>Reads all hits of a text, up to a sensible number.</summary>
        private async Task ReadAsync(string text, string[] fields, CancellationToken ct, bool sorted = true, bool reversed = false)
        {
            var sort = _request.Sort switch { "new" => "timestamp", "old" => "timestamp", "long" => "duration", "short" => "duration", _ => _request.Topic.Length > 0 ? "timestamp" : null };
            var query = Query(text, fields, sorted ? sort : null, _request.Sort is "old" or "short" != reversed);
            var first = await _owner._client.QueryAsync(query, 0, ct).ConfigureAwait(false);
            Add(first.Items);
            var end = Math.Min(first.Total, MaxRelevant);
            Cut = first.Total > end;
            var rest = Enumerable.Range(1, MaxRelevant / MediathekClient.PageSize).Select(n => n * MediathekClient.PageSize).Where(o => o < end);
            foreach (var some in rest.Chunk(5))
            {
                foreach (var page in await Task.WhenAll(some.Select(o => _owner._client.QueryAsync(query, o, ct))).ConfigureAwait(false))
                {
                    Add(page.Items);
                }
            }
        }

        private ListQuery Query(string text, string[] fields, string? sortBy, bool ascending)
            => new(text, fields, _request.Channels, sortBy, ascending, _request.MinMinutes * 60, _request.MaxMinutes * 60);

        private void Add(IEnumerable<MediathekItem> items)
            => _items.AddRange(items.Where(i => i.Timestamp >= _oldest
                && (_request.Channels.Count == 0 || _request.Channels.Contains(i.Channel, StringComparer.Ordinal))
                && (_request.Channels.Count > 0 || _request.Text.Length > 0 || _request.Topic.Length > 0 || !IsForeign(i))
                && _keys.Add(i.Key)));

        /// <summary>arte lists every programme once more for each of its other languages.</summary>
        private static bool IsForeign(MediathekItem item) => item.Channel.StartsWith("ARTE.", StringComparison.Ordinal) && item.Channel != "ARTE.DE";

        private IEnumerable<MediathekItem> Sorted(IEnumerable<MediathekItem> items) => _request.Sort switch
        {
            "old" => items.OrderBy(i => i.Timestamp),
            "long" => items.OrderByDescending(i => i.Duration).ThenByDescending(i => i.Timestamp),
            "short" => items.OrderBy(i => i.Duration).ThenByDescending(i => i.Timestamp),
            _ => items.OrderByDescending(i => i.Timestamp)
        };

        private List<MediathekGroup> Filtered(List<MediathekGroup> groups) => _request.Edition switch
        {
            "ad" => Having(groups, i => i.Edition == Edition.AudioDescription),
            "sign" => Having(groups, i => i.Edition == Edition.SignLanguage),
            "original" => Having(groups, i => i.Edition == Edition.Original),
            "subtitles" => Having(groups, i => i.HasSubtitles || i.Edition == Edition.Subtitled),
            _ => groups
        };

        private static List<MediathekGroup> Having(List<MediathekGroup> groups, Predicate<MediathekItem> wanted) => groups.FindAll(g => g.Items.Exists(wanted));

        private Dictionary<string, double> Scores(string text)
        {
            var phrase = Titles.Fold(text);
            var words = phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return _items.ToDictionary(i => i.Key, i => Score(i, phrase, words, now), StringComparer.Ordinal);
        }

        private static double Score(MediathekItem item, string phrase, string[] words, long now)
        {
            string plain = Titles.Plain(item.Title), title = Titles.Fold(plain), topic = Titles.Fold(item.Topic), all = $" {topic} {title} ";
            double score = 0;
            score += topic == phrase ? 60 : (topic + " ").StartsWith(phrase + " ", StringComparison.Ordinal) ? 35 : 0;
            score += title == phrase ? 70 : (title + " ").StartsWith(phrase + " ", StringComparison.Ordinal) ? 40 : (" " + title + " ").Contains(" " + phrase + " ", StringComparison.Ordinal) ? 30 : 0;
            foreach (var word in words)
            {
                score += (all.Contains($" {word} ", StringComparison.Ordinal) ? 30d : all.Contains(" " + word, StringComparison.Ordinal) ? 20 : all.Contains(word, StringComparison.Ordinal) ? 8 : 0) / words.Length;
            }

            // Whole programmes before clips and announcements.
            if (ExtraRegex().IsMatch(plain) || ExtraRegex().IsMatch(item.Topic))
            {
                score -= 60;
            }

            score += item.Duration switch { < 180 => -35, < 600 => -15, >= 2400 => 12, _ => 0 };
            // ORF and SRF programmes often play only in their own country.
            score -= IsForeign(item) ? 40 : item.Channel is "ORF" or "SRF" ? 25 : 0;
            var days = Math.Max(0, now - item.Timestamp) / 86400d;
            return score - Math.Min(20, 4 * Math.Log10(1 + days));
        }
    }
}
