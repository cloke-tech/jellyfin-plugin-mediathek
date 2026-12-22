using System.Collections.Concurrent;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Mediathek.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediathek.Channel;

/// <summary>Adds Mediathek hits to Jellyfin's own search. It is an internal provider on purpose: results of external
/// providers would replace the hits from the user's library instead of being added to them.</summary>
public class MediathekSearchProvider : IInternalSearchProvider
{
    private static readonly TimeSpan _lifetime = TimeSpan.FromMinutes(10);
    private static readonly ConcurrentDictionary<string, (DateTime Created, Lazy<Task<Hits>> Task)> _searches = new(StringComparer.OrdinalIgnoreCase);
    // Clients show hits in one row; "Alle Treffer" holds the others.
    private const int Shown = 100;
    private const int Prepared = 30;
    private readonly MediathekStore _store;
    private CancellationTokenSource _finishing = new();
    private readonly SearchService _search;
    private readonly StreamResolver _resolver;
    private readonly ItemPublisher _publisher;
    private readonly Archive _archive;
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly ILogger<MediathekSearchProvider> _logger;

    /// <summary>Initializes a new instance of the <see cref="MediathekSearchProvider"/> class.</summary>
    /// <param name="search">Search.</param>
    /// <param name="resolver">Stream resolver.</param>
    /// <param name="publisher">Item publisher.</param>
    /// <param name="library">Library manager.</param>
    /// <param name="users">User manager.</param>
    /// <param name="archive">Old programmes.</param>
    /// <param name="store">Entry store.</param>
    /// <param name="logger">Logger.</param>
    public MediathekSearchProvider(SearchService search, StreamResolver resolver, ItemPublisher publisher, ILibraryManager library, IUserManager users, Archive archive, MediathekStore store, ILogger<MediathekSearchProvider> logger)
    {
        _search = search;
        _resolver = resolver;
        _publisher = publisher;
        _library = library;
        _users = users;
        _archive = archive;
        _store = store;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Mediathek";

    /// <inheritdoc />
    public MetadataPluginType Type => MetadataPluginType.SearchProvider;

    /// <inheritdoc />
    public int Priority => 200;

    /// <inheritdoc />
    public bool CanSearch(SearchProviderQuery query)
        => Plugin.Config.EnableNativeSearch
            && query.SearchTerm.Trim().Length >= 3
            && (query.ParentId is null || query.ParentId == Guid.Empty || IsOurs(query.ParentId.Value))
            && (query.MediaTypes.Length == 0 || query.MediaTypes.Contains(MediaType.Video))
            && (query.IncludeItemTypes.Length > 0 ? query.IncludeItemTypes.Contains(BaseItemKind.Video) : !query.ExcludeItemTypes.Contains(BaseItemKind.Video));

    /// <inheritdoc />
    public async Task<IReadOnlyList<SearchResult>> SearchAsync(SearchProviderQuery query, CancellationToken cancellationToken)
    {
        if (query.UserId is { } userId && userId != Guid.Empty
            && _users.GetUserById(userId) is { } user
            && _library.GetItemById(_publisher.ChannelId) is { } channel
            && !channel.IsVisible(user))
        {
            return [];
        }

        foreach (var old in _searches.Where(s => s.Value.Created < DateTime.UtcNow - _lifetime))
        {
            _searches.TryRemove(old);
        }

        // Clients send several requests per search term; they all share one lookup.
        // Someone searching inside the Mediathek gets more of it than someone searching the whole server.
        var inside = query.ParentId is { } parent && parent != Guid.Empty;
        var term = query.SearchTerm.Trim();
        var search = _searches.GetOrAdd(KeyOf(term, inside), _ => (DateTime.UtcNow, new Lazy<Task<Hits>>(() => Task.Run(() => RunAsync(term, inside)))));
        try
        {
            var found = (await search.Task.Value.WaitAsync(TimeSpan.FromSeconds(40), cancellationToken).ConfigureAwait(false)).Items;

            // Jellyfin finds new items only after a moment; the first answer should already be complete.
            var ids = found.Select(r => r.ItemId).ToArray();
            for (var i = 0; i < 15 && ids.Length > 0 && Visible(ids, query.UserId) < ids.Length; i++)
            {
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            }

            // Hits below the library's own could fall behind a limit because of old Mediathek entries that are
            // hidden afterwards; the response filter puts the library's hits first again.
            return inside || query.Limit is null or >= 200 ? [.. found.Select((r, n) => new SearchResult(r.ItemId, 1000f - n))] : found;
        }
        catch (Exception ex) when (ex is TimeoutException or HttpRequestException)
        {
            _logger.LogWarning("Mediathek-Suche nach \"{Term}\" fehlgeschlagen: {Reason}", term, ex.Message);
            _searches.TryRemove(KeyOf(term, inside), out _);
            return [];
        }
    }

    /// <summary>Gets the hits of a finished search in their order.</summary>
    /// <param name="term">The search term.</param>
    /// <param name="inside">Whether only the Mediathek was searched.</param>
    /// <returns>The hits, or null when there is no such search.</returns>
    public static Hits? HitsOf(string term, bool inside)
        => _searches.TryGetValue(KeyOf(term.Trim(), inside), out var search) && search.Task is { IsValueCreated: true, Value.IsCompletedSuccessfully: true }
            ? search.Task.Value.Result
            : null;

    private int Visible(Guid[] ids, Guid? userId)
    {
        var user = userId is { } id && id != Guid.Empty ? _users.GetUserById(id) : null;
        return _library.GetItemIds(new MediaBrowser.Controller.Entities.InternalItemsQuery(user) { ItemIds = ids, MediaTypes = [MediaType.Video], Recursive = true }).Count;
    }

    private static string KeyOf(string term, bool inside) => (inside ? "+" : "-") + term;

    private bool IsOurs(Guid id) => id == _publisher.ChannelId || _library.GetItemById(id)?.ChannelId == _publisher.ChannelId;

    private async Task FinishAsync(IReadOnlyList<MediathekItem> items, IReadOnlyList<MediathekItem> all, CancellationToken ct)
    {
        try
        {
            await _resolver.ResolveManyAsync(all, TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
            await _publisher.PublishAsync(items, [], ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // a newer search matters more
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Mediathek-Treffer konnten nicht vervollständigt werden");
        }
    }

    private async Task<Hits> RunAsync(string term, bool inside)
    {
        // Apps search with every letter typed; only the last text is worth completing.
        var current = new CancellationTokenSource();
        var before = Interlocked.Exchange(ref _finishing, current);
        await before.CancelAsync().ConfigureAwait(false);
        // Both at once: checking old files takes a few seconds, asking for the current ones as well.
        var archive = Task.Run(() => _archive.SearchAsync(term, TimeSpan.FromSeconds(3)));
        var page = await _search.SearchAsync(new SearchRequest { Text = term, Limit = SearchRequest.All }, CancellationToken.None).ConfigureAwait(false);

        // What is no longer listed follows after the current programmes.
        var listed = page.Groups.SelectMany(g => g.Items).Select(Archive.NameOf).ToHashSet(StringComparer.Ordinal);
        var (kept, complete) = await archive.ConfigureAwait(false);
        if (!complete)
        {
            // By then more has been checked, so the same search may find more.
            _ = Task.Delay(TimeSpan.FromSeconds(40)).ContinueWith(_ => _searches.TryRemove(KeyOf(term, inside), out var _), TaskScheduler.Default);
        }

        List<MediathekGroup> all = [.. page.Groups, .. kept.Where(g => !g.Items.Exists(i => listed.Contains(Archive.NameOf(i))))];
        if (all.Count == 0)
        {
            return new Hits([], []);
        }

        // A programme named like the text appears once, as a folder with everything of it; whoever asks for a certain
        // episode gets the episode. What only has the text in its title stays on its own, because films share names such as "Filme".
        var words = Titles.Fold(page.Corrected ?? term).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var series = SearchService.Coded(term) != term || words.Length == 0 ? [] : all
            .GroupBy(g => Titles.Fold(g.Main.Topic), StringComparer.Ordinal)
            .Where(t => IsNamed(t.Key, words) && t.Skip(1).Any())
            .ToList();
        var inFolders = series.SelectMany(t => t).ToHashSet();
        var single = all.Where(g => !inFolders.Contains(g)).ToList();
        var shown = single.Take(Shown).ToList();
        var folders = series.Select(t => new FoundFolder(Shelves.Found + "t:" + t.First().Main.Topic, t.First().Main.Key, t.Count())).ToList();
        if (single.Count > shown.Count || (folders.Count > 0 && all.Count > Shown))
        {
            folders.Insert(Math.Min(1, folders.Count), new FoundFolder(Shelves.Found + "q:" + (page.Corrected ?? term), all[0].Main.Key, all.Count));
        }

        // Known streams are needed before publishing, otherwise the version list would lack 4K. The rest is looked up when it is opened.
        var items = shown.Select(g => g.Main).ToList();
        var first = shown.Take(Prepared).SelectMany(g => g.Items).ToList();
        foreach (var item in items.Concat(folders.Select(f => _store.Get(f.Picture)).OfType<MediathekItem>()))
        {
            _store.Save(item);
        }

        var resolved = await _resolver.ResolveManyAsync(first, TimeSpan.FromSeconds(1.5), CancellationToken.None).ConfigureAwait(false);
        var ids = await _publisher.PublishAsync(items, folders, CancellationToken.None).ConfigureAwait(false);
        if (!resolved)
        {
            _ = FinishAsync(items, first, current.Token);
        }

        // Library hits score 50 to 100 and stay on top.
        return new Hits(
            [.. items.Where(i => ids.ContainsKey(i.Key)).Select((i, n) => new SearchResult(ids[i.Key], 40f - (n * 0.1f)))],
            [.. folders.Where(f => ids.ContainsKey(f.Id)).Select(f => new FolderHit(ids[f.Id], f.Id.StartsWith(Shelves.Found + "q:", StringComparison.Ordinal), f.Count))]);
    }

    /// <summary>Whether all words occur in a name; short ones only at the start of a word.</summary>
    private static bool IsNamed(string topic, string[] words)
        => topic.Length > 0 && Array.TrueForAll(words, w => (w.Length < 4 ? " " + topic : topic).Contains(w.Length < 4 ? " " + w : w, StringComparison.Ordinal));

    /// <summary>What a search found.</summary>
    /// <param name="Items">Single programmes.</param>
    /// <param name="Folders">Folders, which Jellyfin's search cannot return itself.</param>
    public sealed record Hits(IReadOnlyList<SearchResult> Items, IReadOnlyList<FolderHit> Folders);

    /// <summary>A folder found.</summary>
    /// <param name="Id">Jellyfin id.</param>
    /// <param name="Everything">Whether it holds all hits instead of one programme.</param>
    /// <param name="Count">Programmes inside.</param>
    public sealed record FolderHit(Guid Id, bool Everything, int Count);
}
