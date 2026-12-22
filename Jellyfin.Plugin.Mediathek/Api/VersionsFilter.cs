using System.Collections.Concurrent;
using Jellyfin.Plugin.Mediathek.Services;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Search;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Mediathek.Channel;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.Mediathek.Api;

/// <summary>Shows all qualities on the details page. Jellyfin hides versions from users when their id is not a library
/// item, but its transcoder needs GUIDs as version ids, so the hidden ones are added back for Mediathek items.
/// Clients also load "the item" of a chosen version by its id; that request is answered with the owning item.
/// Lists show each programme once, and Mediathek items can be downloaded like files of the library.</summary>
public class VersionsFilter : IAsyncActionFilter, IAsyncResultFilter
{
    private static readonly ConcurrentDictionary<Guid, Guid> _owners = new();
    private static readonly ConcurrentDictionary<Guid, string> _choices = new();
    private readonly ILibraryManager _library;
    private readonly IMediaSourceManager _sources;
    private readonly IUserManager _users;
    private readonly ItemPublisher _publisher;
    private readonly MediathekStore _store;
    private readonly StreamResolver _resolver;
    private readonly IDtoService _dtos;

    /// <summary>Initializes a new instance of the <see cref="VersionsFilter"/> class.</summary>
    /// <param name="library">Library manager.</param>
    /// <param name="sources">Media source manager.</param>
    /// <param name="users">User manager.</param>
    /// <param name="publisher">Item publisher.</param>
    /// <param name="store">Entry store.</param>
    /// <param name="resolver">Stream resolver.</param>
    /// <param name="dtos">Item descriptions.</param>
    public VersionsFilter(ILibraryManager library, IMediaSourceManager sources, IUserManager users, ItemPublisher publisher, MediathekStore store, StreamResolver resolver, IDtoService dtos)
    {
        _library = library;
        _sources = sources;
        _users = users;
        _publisher = publisher;
        _store = store;
        _resolver = resolver;
        _dtos = dtos;
    }

    /// <summary>Gets the item a version belongs to.</summary>
    /// <param name="id">Id of an item or version.</param>
    /// <returns>The item's id.</returns>
    public static Guid OwnerOf(Guid id) => _owners.GetValueOrDefault(id, id);

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        // Runs before the action, so its own permission checks apply to the owning item.
        if (context.ActionArguments.TryGetValue("itemId", out var value) && value is Guid id && _owners.TryGetValue(id, out var owner))
        {
            context.ActionArguments["itemId"] = owner;
        }

        Arrange(context);
        TakeFilters(context);
        NoteSearch(context);

        // Jellyfin only hands out files of its own disks. The policy for downloads has already been checked here.
        if (context.ActionDescriptor is ControllerActionDescriptor { ControllerName: "Library", ActionName: "GetDownload" }
            && context.ActionArguments.TryGetValue("itemId", out value) && value is Guid wanted
            && _library.GetItemById(wanted) is Video video && video.ChannelId == _publisher.ChannelId
            && _store.Get(MediathekChannel.KeyOf(video.ExternalId) ?? string.Empty) is { } item)
        {
            if (UserOf(context) is { } user && !video.IsVisible(user))
            {
                context.Result = new NotFoundResult();
                return;
            }

            await _resolver.ResolveAsync(item, context.HttpContext.RequestAborted).ConfigureAwait(false);
            var limit = Plugin.Config.PreferredMaxHeight;
            context.Result = item.Sources.OrderBy(s => s.Height <= limit ? 0 : 1).FirstOrDefault() is { } best
                ? new LocalRedirectResult("~/" + MediathekController.Ticket(item.Key, best.Key, null))
                : new NotFoundResult();
            return;
        }

        await next().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        await AddVersionsAsync(context).ConfigureAwait(false);
        if (context.Result is ObjectResult result)
        {
            switch (result.Value)
            {
                case BaseItemDto dto:
                    AllowDownload(context, [dto]);
                    break;
                case QueryFilters filters when context.ActionDescriptor is ControllerActionDescriptor { ActionName: "GetQueryFilters" }:
                    OfferFilters(context, filters);
                    break;
                case QueryResult<BaseItemDto> list:
                    if (context.HttpContext.Items[typeof(Wanted)] is Wanted wanted)
                    {
                        // Everything was asked for, so the page is cut out here.
                        var chosen = Chosen(context, list.Items);
                        result.Value = new QueryResult<BaseItemDto>(wanted.Start, chosen.Count, Tidy(context, [.. chosen.Skip(wanted.Start).Take(wanted.Limit ?? int.MaxValue)]));
                        break;
                    }

                    var some = Tidy(context, list.Items);
                    if (some.Count != list.Items.Count || !ReferenceEquals(some, list.Items))
                    {
                        // Hidden entries of a first page may stand for more behind it, so only what is shown counts there.
                        var total = list.StartIndex == 0 ? some.Count : Math.Max(some.Count, list.TotalRecordCount - (list.Items.Count - some.Count));
                        result.Value = new QueryResult<BaseItemDto>(list.StartIndex, total, some);
                    }

                    break;
                case SearchHintResult hints when FoldersFound(context) is { Count: > 0 } found:
                    var added = found.Select(d => new SearchHint
                    {
                        Id = d.Id, Name = d.Name, Type = d.Type, IsFolder = true, ChannelId = d.ChannelId, PrimaryImageAspectRatio = 16d / 9,
                        PrimaryImageTag = d.ImageTags?.GetValueOrDefault(MediaBrowser.Model.Entities.ImageType.Primary)
                    });
                    result.Value = new SearchHintResult([.. hints.SearchHints.Where(h => h.ChannelId != _publisher.ChannelId), .. added, .. hints.SearchHints.Where(h => h.ChannelId == _publisher.ChannelId)], hints.TotalRecordCount + found.Count);
                    break;
                case IEnumerable<BaseItemDto> items:
                    result.Value = Tidy(context, [.. items]);
                    break;
            }
        }

        await next().ConfigureAwait(false);
    }

    /// <summary>Clients open folders sorted by name. For the Mediathek the newest programmes come first, and the main folders
    /// keep their own order. Any order chosen by the visitor stays.</summary>
    private void Arrange(ActionExecutingContext context)
    {
        var given = context.ActionArguments;
        if (context.ActionDescriptor is not ControllerActionDescriptor { ControllerName: "Items" }
            || !given.TryGetValue("parentId", out var value) || value is not Guid parent
            || !given.TryGetValue("sortBy", out value) || value is not ItemSortBy[] sort
            || !(sort.Length == 0 || (sort is [ItemSortBy.IsFolder, ItemSortBy.SortName] or [ItemSortBy.SortName] && !(given.TryGetValue("sortOrder", out value) && value is SortOrder[] and [SortOrder.Descending, ..])))
            || (given.TryGetValue("searchTerm", out value) && value is string { Length: > 0 }))
        {
            return;
        }

        var folder = parent == _publisher.ChannelId ? string.Empty : _library.GetItemById(parent) is { } item && item.ChannelId == _publisher.ChannelId ? item.ExternalId : null;
        if (folder is null)
        {
            return;
        }

        if (Shelves.Plain(folder).StartsWith("q:", StringComparison.Ordinal))
        {
            // The best hits first.
            given["sortBy"] = new[] { ItemSortBy.IndexNumber };
            given["sortOrder"] = new[] { SortOrder.Ascending };
        }
        else if (folder is "" or Shelves.Channels or Shelves.Letters)
        {
            given["sortBy"] = new[] { ItemSortBy.IndexNumber };
            given["sortOrder"] = new[] { SortOrder.Ascending };
        }
        else if (Shelves.Find(folder)?.Request is not null)
        {
            given["sortBy"] = new[] { ItemSortBy.PremiereDate };
            given["sortOrder"] = new[] { SortOrder.Descending };
        }
    }

    private static object? Given(IDictionary<string, object?> arguments, string name) => arguments.TryGetValue(name, out var value) ? value : null;

    private static Guid IdOf(string choice)
    {
        var id = ("mediathek filter " + choice).GetMD5();
        _choices[id] = choice;
        return id;
    }

    private MediathekItem? EntryOf(Guid id) => _store.Get(MediathekChannel.KeyOf(_library.GetItemById(id)?.ExternalId) ?? string.Empty);

    /// <summary>Jellyfin's filter dialog only shows genres; broadcasters, lengths and editions are offered along with them.</summary>
    private void OfferFilters(ActionContext context, QueryFilters filters)
    {
        if (!Guid.TryParse(context.HttpContext.Request.Query["parentId"], out var id) || _library.GetItemById(id) is not Folder folder
            || (folder.ChannelId != _publisher.ChannelId && id != _publisher.ChannelId))
        {
            return;
        }

        var entries = _library.GetItemList(new InternalItemsQuery { ParentId = id })
            .Select(i => _store.Get(MediathekChannel.KeyOf(i.ExternalId) ?? string.Empty)).OfType<MediathekItem>().ToList();
        filters.Genres = [.. entries.Select(Kinds.GenreOf).Distinct().Order()
            .Concat(entries.SelectMany(i => Kinds.TagsOf(i, _store)).Where(t => t != "4K").Distinct().OrderBy(t => t.StartsWith("Sender", StringComparison.Ordinal) ? 0 : t.StartsWith("Länge", StringComparison.Ordinal) ? 1 : 2).ThenBy(t => t == "Länge: bis 15 Min." ? string.Empty : t))
            .Select(name => new NameGuidPair { Name = name, Id = IdOf(name) })];
    }

    /// <summary>Takes over the filters Jellyfin cannot answer for channel items.</summary>
    private void TakeFilters(ActionExecutingContext context)
    {
        var given = context.ActionArguments;
        if (context.ActionDescriptor is not ControllerActionDescriptor { ControllerName: "Items" }
            || !given.TryGetValue("parentId", out var value) || value is not Guid parent
            || _library.GetItemById(parent) is not Folder folder || folder.ChannelId != _publisher.ChannelId)
        {
            return;
        }

        var genres = Given(given, "genreIds") as Guid[] ?? [];
        var wanted = new Wanted([.. genres], Given(given, "isHd") as bool?, Given(given, "is4K") as bool?, Given(given, "hasSubtitles") as bool?, Given(given, "startIndex") as int? ?? 0, Given(given, "limit") as int?);
        if (genres.Length == 0 && wanted.Hd is null && wanted.Uhd is null && wanted.Subtitles is null)
        {
            return;
        }

        given["genreIds"] = Array.Empty<Guid>();
        given["isHd"] = given["is4K"] = given["hasSubtitles"] = given["startIndex"] = given["limit"] = null;
        context.HttpContext.Items[typeof(Wanted)] = wanted;
    }

    private IReadOnlyList<BaseItemDto> Chosen(ActionContext context, IReadOnlyList<BaseItemDto> items)
        => context.HttpContext.Items[typeof(Wanted)] is Wanted wanted ? [.. items.Where(i => EntryOf(i.Id) is { } entry && Matches(entry, wanted))] : items;

    private bool Matches(MediathekItem item, Wanted wanted)
    {
        var height = item.Sources.Count > 0 ? item.Sources.Max(s => s.Height) : item.UrlHd.Length > 0 ? 1080 : 540;
        var tags = Kinds.TagsOf(item, _store).ToList();
        if ((wanted.Hd is { } hd && height >= 720 != hd) || (wanted.Uhd is { } uhd && height >= 2160 != uhd) || (wanted.Subtitles is { } text && tags.Contains("Mit Untertiteln") != text))
        {
            return false;
        }

        if (wanted.Ids.Count == 0)
        {
            return true;
        }

        // Within genre, broadcaster and length one match is enough; every chosen edition must exist.
        var left = wanted.Ids.ToHashSet();
        var known = tags.Append(Kinds.GenreOf(item)).ToDictionary(IdOf, t => t);
        var hits = left.Where(known.ContainsKey).Select(i => Kinds.GroupOf(known[i])).ToHashSet();
        return left.Where(i => !known.ContainsKey(i)).All(i => _choices.TryGetValue(i, out var name) && Kinds.GroupOf(name) is { } group && group != "Mit" && hits.Contains(group));
    }

    private User? UserOf(ActionContext context)
    {
        // Programs with an API key have no user of their own but may name one.
        var known = Guid.TryParse(context.HttpContext.User.FindFirst("Jellyfin-UserId")?.Value, out var id) && id != Guid.Empty;
        return known || (Guid.TryParse(context.HttpContext.Request.Query["userId"], out id) && id != Guid.Empty) ? _users.GetUserById(id) : null;
    }

    private bool IsOurs(BaseItemDto dto) => dto.ChannelId == _publisher.ChannelId && dto.IsFolder != true;

    private void AllowDownload(ActionContext context, IEnumerable<BaseItemDto> items)
    {
        User? user = null;
        foreach (var dto in items.Where(IsOurs))
        {
            user ??= UserOf(context);
            dto.CanDownload = user?.HasPermission(PermissionKind.EnableContentDownloading) == true;
        }
    }

    /// <summary>Leaves one entry per programme. Jellyfin keeps one item per folder a programme was listed in, and its own
    /// search also finds those of former visits.</summary>
    private IReadOnlyList<BaseItemDto> Tidy(ActionContext context, IReadOnlyList<BaseItemDto> items)
    {
        // Without pictures clients would show squares, which cut off the wide pictures that arrive later.
        foreach (var dto in items.Where(i => i.ChannelId == _publisher.ChannelId))
        {
            dto.PrimaryImageAspectRatio = 16d / 9;
        }

        var folders = FoldersFound(context);
        foreach (var dto in folders)
        {
            dto.PrimaryImageAspectRatio = 16d / 9;
        }

        if (!items.Any(IsOurs))
        {
            return folders.Count == 0 ? items : [.. items, .. folders];
        }

        AllowDownload(context, items);
        var query = context.HttpContext.Request.Query;
        var ours = items.Where(IsOurs).ToList();
        if (query["searchTerm"].ToString() is { Length: > 0 } term)
        {
            var inside = Guid.TryParse(query["parentId"], out var parent) && parent != Guid.Empty;
            if (MediathekSearchProvider.HitsOf(term, inside) is { } hits && (hits.Items.Count > 0 || hits.Folders.Count > 0))
            {
                var order = hits.Items.Select((r, n) => (id: r.ItemId, n)).ToDictionary(h => h.id, h => h.n);
                ours = [.. ours.Where(i => order.ContainsKey(i.Id)).OrderBy(i => order[i.Id])];
            }
        }
        else if (Guid.TryParse(query["parentId"], out var folder) && folder != _publisher.ChannelId && context.ActionDescriptor is ControllerActionDescriptor { ActionName: not "GetLatestMedia" })
        {
            return items; // a folder was already put together by the channel
        }

        var best = new Dictionary<string, BaseItemDto>(StringComparer.Ordinal);
        var rank = new Dictionary<string, int>(StringComparer.Ordinal);
        var names = new List<string>();
        foreach (var dto in ours)
        {
            var item = _store.Get(MediathekChannel.KeyOf(_library.GetItemById(dto.Id)?.ExternalId) ?? string.Empty);
            var name = item is null ? dto.Id.ToString() : Titles.KeyOf(item);
            var value = item is null || item.Edition == Edition.Main ? 0 : 1;
            if (!best.ContainsKey(name))
            {
                names.Add(name);
            }

            if (!rank.TryGetValue(name, out var known) || value < known)
            {
                best[name] = dto;
                rank[name] = value;
            }
        }

        return [.. items.Where(i => !IsOurs(i)), .. folders, .. names.Select(n => best[n])];
    }

    /// <summary>Remembers a search whose answer may name folders of the Mediathek.</summary>
    private void NoteSearch(ActionExecutingContext context)
    {
        var given = context.ActionArguments;
        if (context.ActionDescriptor is not ControllerActionDescriptor { ControllerName: "Items" or "Search" }
            || Given(given, "searchTerm") is not string term || term.Trim().Length < 3 || !Plugin.Config.EnableNativeSearch
            || Given(given, "startIndex") is > 0
            || (Given(given, "mediaTypes") is MediaType[] { Length: > 0 } media && !media.Contains(MediaType.Video)))
        {
            return;
        }

        // The same conditions as those of the search provider, because a folder stands for videos.
        var asked = Given(given, "includeItemTypes") as BaseItemKind[] ?? [];
        var refused = Given(given, "excludeItemTypes") as BaseItemKind[] ?? [];
        if (asked.Length > 0 ? !asked.Contains(BaseItemKind.Video) : refused.Contains(BaseItemKind.Video))
        {
            return;
        }

        var parent = Given(given, "parentId") as Guid? ?? Guid.Empty;
        if (parent == Guid.Empty || parent == _publisher.ChannelId || _library.GetItemById(parent)?.ChannelId == _publisher.ChannelId)
        {
            context.HttpContext.Items[typeof(Search)] = new Search(term, parent != Guid.Empty);
        }
    }

    /// <summary>The folders of a search. Jellyfin's own search only returns videos when a client asks for these.</summary>
    private List<BaseItemDto> FoldersFound(ActionContext context)
    {
        if (context.HttpContext.Items[typeof(Search)] is not Search search
            || MediathekSearchProvider.HitsOf(search.Term, search.Inside) is not { Folders.Count: > 0 } hits
            || _library.GetItemById(_publisher.ChannelId) is not { } channel)
        {
            return [];
        }

        var user = UserOf(context);
        if (user is not null && !channel.IsVisible(user))
        {
            return [];
        }

        var found = new List<BaseItemDto>();
        foreach (var hit in hits.Folders)
        {
            if (_library.GetItemById(hit.Id) is not { } folder)
            {
                continue;
            }

            var dto = _dtos.GetBaseItemDto(folder, new DtoOptions(false), user);
            dto.ChildCount = hit.Count;
            if (hit.Everything)
            {
                dto.Name = "Alle " + hit.Count.ToString("N0", System.Globalization.CultureInfo.GetCultureInfo("de-DE")) + " Treffer";
            }

            found.Add(dto);
        }

        return found;
    }

    private async Task AddVersionsAsync(ResultExecutingContext context)
    {
        if (context.Result is not ObjectResult { Value: BaseItemDto { MediaSources.Length: > 0, ChannelId: { } channelId } dto }
            || channelId != _publisher.ChannelId
            || _library.GetItemById(dto.Id) is not Video video
            || UserOf(context) is not { } user)
        {
            return;
        }

        if (_owners.Count > 20000)
        {
            _owners.Clear();
        }

        var shown = dto.MediaSources;
        // The same list is used for playback, so every version shown can also be played.
        var all = await _sources.GetPlaybackMediaSources(video, user, false, true, context.HttpContext.RequestAborted).ConfigureAwait(false);
        var hidden = all.Where(s => shown.All(o => o.Id != s.Id)).ToList();
        foreach (var source in hidden)
        {
            source.SupportsTranscoding = shown[0].SupportsTranscoding;
            if (Guid.TryParse(source.Id, out var id))
            {
                _owners[id] = dto.Id;
            }
        }

        dto.MediaSources = [.. shown, .. hidden];
        dto.MediaSourceCount = dto.MediaSources.Length;
    }

    private sealed record Wanted(IReadOnlyList<Guid> Ids, bool? Hd, bool? Uhd, bool? Subtitles, int Start, int? Limit);

    private sealed record Search(string Term, bool Inside);
}
