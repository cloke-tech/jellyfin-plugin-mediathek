using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediathek.Services;

/// <summary>Programmes that old film lists knew and the current one no longer lists. Most of their files are deleted, so every
/// entry is checked before it is shown. The database is built by archiv_aufbauen.py; without it the archive is simply empty.</summary>
public class Archive
{
    private const string Columns = "f.sender, f.thema, f.titel, f.text, f.zeit, f.dauer, f.seite, f.url, f.klein, f.hd";
    private const int MaxChecks = 400;

    // Where old files survive most often; measured on samples in December 2026.
    private static readonly string[] _lasting = ["apasfiis.sf.apa.at/ipad/cms-worldwide", "pdodswr", "cdn-storage.br.de", "odgeomdr", "mediandr", "rodlzdf", "tvdownloaddw", "avod.ard.de", "wdrmedien"];
    private static readonly TimeSpan _trust = TimeSpan.FromDays(3);
    private readonly IHttpClientFactory _http;
    private readonly MediathekStore _store;
    private readonly ILogger<Archive> _logger;
    private readonly string _database;
    private readonly string _stateFile;
    private readonly SemaphoreSlim _slots = new(16);
    private readonly SemaphoreSlim _quiet = new(4);
    private CancellationTokenSource _rest = new();
    private readonly Lock _lock = new();
    private readonly ConcurrentDictionary<string, State> _state;

    /// <summary>Initializes a new instance of the <see cref="Archive"/> class.</summary>
    /// <param name="http">HTTP.</param>
    /// <param name="store">Entry store.</param>
    /// <param name="paths">Application paths.</param>
    /// <param name="logger">Logger.</param>
    public Archive(IHttpClientFactory http, MediathekStore store, IApplicationPaths paths, ILogger<Archive> logger)
    {
        _http = http;
        _store = store;
        _logger = logger;
        _database = Path.Combine(paths.DataPath, "mediathek", "archiv.db");
        _stateFile = Path.Combine(paths.DataPath, "mediathek", "archiv-geprueft.json");
        try
        {
            _state = File.Exists(_stateFile) ? new(JsonSerializer.Deserialize<Dictionary<string, State>>(File.ReadAllBytes(_stateFile)) ?? [], StringComparer.Ordinal) : new(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            _logger.LogWarning(ex, "Geprüfte Archiv-Einträge nicht lesbar");
            _state = new(StringComparer.Ordinal);
        }
    }

    /// <summary>Gets a value indicating whether there is an archive.</summary>
    public bool Exists => File.Exists(_database);

    /// <summary>Searches titles and series.</summary>
    /// <param name="text">The words.</param>
    /// <param name="limit">Time for checking.</param>
    /// <returns>The programmes whose files still exist, and whether all candidates were checked.</returns>
    public async Task<(IReadOnlyList<MediathekGroup> Groups, bool Complete)> SearchAsync(string text, TimeSpan limit)
    {
        var words = Titles.Fold(SearchService.Coded(text)).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!Exists || words.Length == 0)
        {
            return ([], true);
        }

        // Folded words hold only letters and digits; the quotes keep FTS from reading AND or NEAR as operators.
        var match = string.Join(' ', words.Select(w => $"\"{w}\"*"));
        var items = Query($"SELECT {Columns} FROM suche s JOIN film f ON f.id = s.rowid WHERE suche MATCH $q ORDER BY f.dauer < 1200, bm25(suche), f.zeit DESC LIMIT 1500", match);
        // The newest search gets all connections.
        var rest = new CancellationTokenSource(limit + TimeSpan.FromSeconds(30));
        await Interlocked.Exchange(ref _rest, rest).CancelAsync().ConfigureAwait(false);
        var (alive, complete) = await AliveAsync(items, limit, _slots, rest.Token).ConfigureAwait(false);
        return ([.. Link(Titles.Group(alive))], complete);
    }

    /// <summary>Gets programmes known to be available, the latest check first.</summary>
    /// <param name="count">Most programmes wanted.</param>
    /// <returns>The programmes.</returns>
    public IReadOnlyList<MediathekItem> Available(int count)
        => [.. _state.Where(s => s.Value.Alive).OrderByDescending(s => s.Value.Checked).Select(s => _store.Get(s.Key)).OfType<MediathekItem>().Where(i => i.Duration >= 1200)
            .DistinctBy(NameOf).Take(count)];

    /// <summary>Looks for more available programmes to fill the archive's folder.</summary>
    /// <param name="count">Entries to check.</param>
    /// <returns>A task.</returns>
    public async Task ExploreAsync(int count)
    {
        if (Exists)
        {
            await AliveAsync(Query($"SELECT {Columns} FROM film f WHERE f.id IN (SELECT id FROM film WHERE dauer >= 2400 ORDER BY random() LIMIT $q)", count), TimeSpan.FromMinutes(3), _quiet, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Gets what two entries of the same programme have in common.</summary>
    /// <param name="item">The entry.</param>
    /// <returns>The text.</returns>
    public static string NameOf(MediathekItem item) => Titles.Fold(item.Topic) + "|" + Titles.Fold(item.Title);

    private IEnumerable<MediathekGroup> Link(List<MediathekGroup> groups)
    {
        foreach (var group in groups)
        {
            group.Main.Versions = [.. group.Items.Skip(1).Select(i => i.Key)];
            foreach (var item in group.Items)
            {
                _store.Save(item);
            }

            yield return group;
        }
    }

    private async Task<(List<MediathekItem> Alive, bool Complete)> AliveAsync(IReadOnlyList<MediathekItem> items, TimeSpan limit, SemaphoreSlim slots, CancellationToken ct)
    {
        // Checking goes on for a while after the visitor got an answer; the next search then knows more.
        var open = items.Where(i => !_state.TryGetValue(i.Key, out var s) || (s.Alive && s.Checked <= DateTime.UtcNow - _trust))
            .OrderBy(i => Array.FindIndex(_lasting, h => i.UrlVideo.Contains(h, StringComparison.Ordinal)) is >= 0 and var n ? n : _lasting.Length)
            .Take(MaxChecks).ToList();
        var checks = Task.WhenAll(open.Select(i => CheckAsync(i, slots, ct)));
        _ = checks.ContinueWith(
            _ => Remember(),
            TaskScheduler.Default);
        await Task.WhenAny(checks, Task.Delay(limit)).ConfigureAwait(false);

        var alive = new List<MediathekItem>();
        foreach (var item in items)
        {
            if (_state.TryGetValue(item.Key, out var state) && state.Alive)
            {
                Reduce(item, state);
                alive.Add(_store.Merge(item));
            }
        }

        return (alive, checks.IsCompleted);
    }

    private async Task<bool> CheckAsync(MediathekItem item, SemaphoreSlim slots, CancellationToken ct)
    {
        try
        {
            await slots.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // The qualities are deleted separately at times. Null means that the server gave no clear answer.
                var normal = await ReachableAsync(item.UrlVideo, ct).ConfigureAwait(false);
                var hd = item.UrlHd.Length > 0 && normal != null ? await ReachableAsync(item.UrlHd, ct).ConfigureAwait(false) : false;
                if (normal is null || hd is null)
                {
                    return false;
                }

                var state = new State(normal.Value || hd.Value, normal.Value, hd.Value, DateTime.UtcNow);
                Reduce(item, state);
                _state[item.Key] = state;
                if (state.Alive)
                {
                    _store.Save(_store.Merge(item));
                }

                return state.Alive;
            }
            finally
            {
                slots.Release();
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static void Reduce(MediathekItem item, State state)
    {
        if (!state.Normal && state.Alive)
        {
            item.UrlVideo = item.UrlHd;
        }

        if (!state.Hd)
        {
            item.UrlHd = string.Empty;
        }

        item.UrlLow = string.Empty;
    }

    private async Task<bool?> ReachableAsync(string url, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new RangeHeaderValue(0, 1);
            using var response = await _http.CreateClient(NamedClient.Default).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return !StreamResolver.IsBlocked(response.RequestMessage?.RequestUri) && response.Content.Headers.ContentType?.MediaType is { } type && (type.StartsWith("video/", StringComparison.OrdinalIgnoreCase) || type.StartsWith("application/", StringComparison.OrdinalIgnoreCase));
            }

            return (int)response.StatusCode is >= 400 and < 500 and not 429 and not 408 ? false : null;
        }
        catch (HttpRequestException ex)
        {
            return ex.HttpRequestError == HttpRequestError.NameResolutionError ? false : null;
        }
    }

    private List<MediathekItem> Query(string sql, object value)
    {
        var items = new List<MediathekItem>();
        try
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            db.Open();
            using var command = db.CreateCommand();
#pragma warning disable CA2100 // only constants
            command.CommandText = sql;
#pragma warning restore CA2100
            command.Parameters.AddWithValue("$q", value);
            using var r = command.ExecuteReader();
            while (r.Read())
            {
                var item = new MediathekItem
                {
                    Channel = r.GetString(0), Topic = r.GetString(1), Title = r.GetString(2), Description = r.GetString(3), Timestamp = r.GetInt64(4),
                    Duration = r.GetInt32(5), Website = r.GetString(6), UrlVideo = r.GetString(7), UrlLow = r.GetString(8), UrlHd = r.GetString(9), Archived = true
                };
                item.Key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{item.Channel}|{item.Title}|{item.UrlVideo}"))))[..20];
                items.Add(item);
            }
        }
        catch (SqliteException ex)
        {
            _logger.LogWarning(ex, "Mediathek-Archiv nicht lesbar");
        }

        return items;
    }

    private void Remember()
    {
        lock (_lock)
        {
            try
            {
                File.WriteAllBytes(_stateFile + ".tmp", JsonSerializer.SerializeToUtf8Bytes(_state.ToDictionary()));
                File.Move(_stateFile + ".tmp", _stateFile, true);
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "Geprüfte Archiv-Einträge nicht gespeichert");
            }
        }
    }

    /// <summary>Result of a check.</summary>
    /// <param name="Alive">Whether anything is left.</param>
    /// <param name="Normal">Whether the standard quality is left.</param>
    /// <param name="Hd">Whether the HD quality is left.</param>
    /// <param name="Checked">When it was checked.</param>
    public record State(bool Alive, bool Normal, bool Hd, DateTime Checked);
}
