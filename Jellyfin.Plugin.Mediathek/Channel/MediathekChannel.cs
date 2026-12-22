using Jellyfin.Plugin.Mediathek.Services;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediathek.Channel;

/// <summary>The Mediathek as a Jellyfin channel; works in every client.</summary>
public class MediathekChannel : IChannel, IHasCacheKey, IRequiresMediaInfoCallback
{
    /// <summary>The channel name.</summary>
    public const string ChannelName = "Mediathek";

    /// <summary>The folder with recent results.</summary>
    public const string RecentFolder = Shelves.Recent;

    private const int PageSize = 100;
    private const int AtOnce = 200;

    // Set while the plugin itself opens a folder to have all of it created.
    private static readonly AsyncLocal<bool> _everything = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _whole = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _filling = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _turn = new(1);
    private readonly IServiceProvider _services;
    private readonly ILogger<MediathekChannel> _logger;
    private static readonly TimeSpan _lifetime = TimeSpan.FromMinutes(10);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Created, IReadOnlyList<MediathekGroup> Groups)> _lists = new(StringComparer.Ordinal);

    private readonly SearchService _search;
    private readonly StreamResolver _resolver;
    private readonly Vocabulary _vocabulary;
    private readonly MediathekStore _store;
    private readonly IServerApplicationHost _host;
    private readonly Archive _archive;

    /// <summary>Initializes a new instance of the <see cref="MediathekChannel"/> class.</summary>
    /// <param name="search">Search.</param>
    /// <param name="resolver">Stream resolver.</param>
    /// <param name="vocabulary">Known programmes.</param>
    /// <param name="store">Entry store.</param>
    /// <param name="host">Server host.</param>
    /// <param name="archive">Old programmes.</param>
    /// <param name="services">Services; the publisher itself needs the channels.</param>
    /// <param name="logger">Logger.</param>
    public MediathekChannel(SearchService search, StreamResolver resolver, Vocabulary vocabulary, MediathekStore store, IServerApplicationHost host, Archive archive, IServiceProvider services, ILogger<MediathekChannel> logger)
    {
        _search = search;
        _resolver = resolver;
        _vocabulary = vocabulary;
        _store = store;
        _host = host;
        _archive = archive;
        _services = services;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => ChannelName;

    /// <inheritdoc />
    public string Description => "Mediatheken von ARD, ZDF, ARTE, 3sat und weiteren öffentlich-rechtlichen Sendern";

    /// <inheritdoc />
    public string DataVersion => "2";

    /// <inheritdoc />
    public string HomePageUrl => "https://mediathekviewweb.de";

    /// <inheritdoc />
    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;

    /// <summary>Gets the entry key out of an external id.</summary>
    /// <param name="externalId">The external id.</param>
    /// <returns>The key, or null.</returns>
    public static string? KeyOf(string? externalId)
        => externalId?.LastIndexOf('|') is int i and >= 0 ? externalId[(i + 1)..] : null;

    /// <inheritdoc />
    public string? GetCacheKey(string? userId) => (_everything.Value ? "+" : string.Empty) + _store.Version + "-" + PublishedSince().Ticks;

    /// <summary>When settings or the plugin itself last changed; items saved by Jellyfin before that are outdated,
    /// because their versions may have other ids or another order.</summary>
    private static DateTime PublishedSince()
    {
        var plugin = File.GetLastWriteTimeUtc(typeof(MediathekChannel).Assembly.Location);
        var settings = Plugin.Instance is { } p && File.Exists(p.ConfigurationFilePath) ? File.GetLastWriteTimeUtc(p.ConfigurationFilePath) : plugin;
        return settings > plugin ? settings : plugin;
    }

    /// <inheritdoc />
    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        ContentTypes = [ChannelMediaContentType.Clip],
        MediaTypes = [ChannelMediaType.Video]
    };

    /// <inheritdoc />
    public bool IsEnabledFor(string userId) => true;

    /// <inheritdoc />
    public IEnumerable<ImageType> GetSupportedChannelImages() => [ImageType.Primary];

    /// <inheritdoc />
    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken)
        => Task.FromResult(new DynamicImageResponse
        {
            HasImage = true,
            Format = MediaBrowser.Model.Drawing.ImageFormat.Png,
            Stream = GetType().Assembly.GetManifestResourceStream("Jellyfin.Plugin.Mediathek.Web.logo.png")
        });

    /// <inheritdoc />
    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(query.FolderId))
        {
            _ = _vocabulary.RefreshAsync();
            return Listing(Folders(Shelves.Root()));
        }

        if (query.FolderId == Shelves.Channels)
        {
            return Listing(Folders(PluginConfiguration.Lines(Plugin.Config.BrowseChannels).Distinct().Select(c => Shelves.Find("c:" + c)!)));
        }

        if (query.FolderId == Shelves.Letters)
        {
            return Listing(Folders("ABCDEFGHIJKLMNOPQRSTUVWXYZ0".Select(c => Shelves.Find("l:" + c)!)));
        }

        if (query.FolderId.StartsWith("l:", StringComparison.Ordinal))
        {
            return Listing(Folders(_vocabulary.Topics(query.FolderId[2..]).Select(t => Shelves.Find("t:" + t)!)));
        }

        IReadOnlyList<MediathekItem> items;
        List<ChannelItemInfo> folders = [];
        if (query.FolderId == RecentFolder)
        {
            items = _store.Recent();
            folders = Folders(_store.RecentFolders().Select(f => Shelves.Find(f.Id)).OfType<Shelf>());
        }
        else if (query.FolderId == Shelves.Archive)
        {
            items = _archive.Available(200);
            if (!await _resolver.ResolveManyAsync(items, TimeSpan.FromSeconds(6), cancellationToken).ConfigureAwait(false))
            {
                _ = _resolver.ResolveManyAsync(items, TimeSpan.FromMinutes(2), CancellationToken.None).ContinueWith(_ => _store.Bump(), TaskScheduler.Default);
            }
        }
        else if (Shelves.Find(query.FolderId)?.Request is { } request)
        {
            // Every search makes Jellyfin ask again for all lists, and every page of a list is a visit of its own.
            var known = _lists.TryGetValue(query.FolderId, out var list) && list.Created > DateTime.UtcNow - _lifetime;
            if (!known)
            {
                list = (DateTime.UtcNow, await FindAsync(query.FolderId, request, TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false));
                Remember(query.FolderId, list.Groups);
            }

            items = [.. list.Groups.Select(g => g.Main)];

            // Jellyfin creates an item per programme before it answers, which takes long the first time. The visitor gets the
            // first pages and the rest follows in the background.
            if (items.Count > AtOnce && !_everything.Value && !_whole.ContainsKey(query.FolderId))
            {
                items = [.. items.Take(AtOnce)];
                if (_filling.TryAdd(query.FolderId, true))
                {
                    _ = FillAsync(query.FolderId);
                }
            }

            // Lists can be thousands long. The first page is complete at once, the others get their pictures when they are
            // shown and their qualities when they are opened.
            var first = items.Take(PageSize).ToList();
            if (!known && !await _resolver.ResolveManyAsync(first, TimeSpan.FromSeconds(4), cancellationToken).ConfigureAwait(false))
            {
                // The rest continues in the background; the next visit then lists it completely.
                _ = _resolver.ResolveManyAsync(first, TimeSpan.FromMinutes(2), CancellationToken.None).ContinueWith(_ => _store.Bump(), TaskScheduler.Default);
            }
        }
        else
        {
            return new ChannelItemResult { Items = [], TotalRecordCount = 0 };
        }

        // Without streams an entry is expired or blocked in this country.
        var playable = items.Where(i => i.ResolvedAt is null || i.Sources.Count > 0).ToList();

        return new ChannelItemResult
        {
            Items = [.. folders, .. playable.Select((i, n) => ToInfo(query.FolderId, i, n + 1))],
            TotalRecordCount = folders.Count + playable.Count
        };
    }

    /// <inheritdoc />
    public async Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken cancellationToken)
    {
        if (KeyOf(id) is not { } key || _store.Get(key) is not { } item)
        {
            return [];
        }

        if (item.ResolvedAt is null)
        {
            await _resolver.ResolveAsync(item, cancellationToken).ConfigureAwait(false);
        }

        // Jellyfin adds these to the default source that was published with the item: the best one, or the listed address.
        var folder = id[..id.LastIndexOf('|')];
        return item.Rough.Contains(folder) ? (item.Sources.Count > 0 ? Sources(folder, item, true) : []) : Sources(folder, item).Skip(1);
    }

    /// <summary>Finds what a folder holds, including programmes of the archive for a programme or a search.</summary>
    private async Task<IReadOnlyList<MediathekGroup>> FindAsync(string folder, SearchRequest request, TimeSpan patience, CancellationToken cancellationToken, bool again = false)
    {
        var plain = Shelves.Plain(folder);
        var topic = plain.StartsWith("t:", StringComparison.Ordinal);
        if (!topic && !plain.StartsWith("q:", StringComparison.Ordinal))
        {
            return (await _search.SearchAsync(request, cancellationToken).ConfigureAwait(false)).Groups;
        }

        var archive = Task.Run(() => _archive.SearchAsync(topic ? request.Topic : request.Text, patience), CancellationToken.None);
        var groups = (await _search.SearchAsync(request, cancellationToken).ConfigureAwait(false)).Groups;
        var (kept, complete) = await archive.ConfigureAwait(false);
        if (!complete && !again)
        {
            _ = CompleteAsync(folder, request);
        }

        var listed = groups.SelectMany(g => g.Items).Select(Archive.NameOf).ToHashSet(StringComparer.Ordinal);
        var name = Titles.Fold(request.Topic);
        return [.. groups, .. kept.Where(g => !g.Items.Exists(i => listed.Contains(Archive.NameOf(i))) && (!topic || Titles.Fold(g.Main.Topic) == name))];
    }

    /// <summary>Lets Jellyfin create the items of a long list while visitors already see its beginning.</summary>
    private async Task FillAsync(string folder)
    {
        await _turn.WaitAsync().ConfigureAwait(false);
        try
        {
            _everything.Value = true;
            await _services.GetRequiredService<ItemPublisher>().OpenAsync(folder, CancellationToken.None).ConfigureAwait(false);
            _whole[folder] = true;
            _store.Bump();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Lange Liste {Folder} nicht vollständig angelegt", folder);
        }
        finally
        {
            _everything.Value = false;
            _filling.TryRemove(folder, out _);
            _turn.Release();
        }
    }

    /// <summary>Checks the rest of the archive after the visitor got a first answer.</summary>
    private async Task CompleteAsync(string folder, SearchRequest request)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
            var groups = await FindAsync(folder, request, TimeSpan.FromSeconds(30), CancellationToken.None, true).ConfigureAwait(false);
            if (!_lists.TryGetValue(folder, out var before) || before.Groups.Count != groups.Count)
            {
                Remember(folder, groups);
                _store.Bump();
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            // The next visit tries again.
            _lists.TryRemove(folder, out _);
        }
    }

    private void Remember(string folder, IReadOnlyList<MediathekGroup> groups)
    {
        foreach (var old in _lists.Where(l => l.Value.Created < DateTime.UtcNow - _lifetime))
        {
            _lists.TryRemove(old);
        }

        _lists[folder] = (DateTime.UtcNow, groups);
    }

    private static ChannelItemResult Listing(List<ChannelItemInfo> folders) => new() { Items = folders, TotalRecordCount = folders.Count };

    private List<ChannelItemInfo> Folders(IEnumerable<Shelf> shelves)
    {
        var url = _host.GetApiUrlForLocalAccess(allowHttps: false);
        var order = 0;
        return shelves.Select(s => new ChannelItemInfo
        {
            Id = s.Id,
            Name = s.Name,
            Type = ChannelItemType.Folder,
            FolderType = ChannelFolderType.Container,
            ImageUrl = $"{url}/Mediathek/Tile?id={Uri.EscapeDataString(s.Id)}",
            IndexNumber = ++order
        }).ToList();
    }

    /// <summary>The title comes first, because cards cut off what is long; the programme follows unless the folder already says it.</summary>
    private static string NameOf(string folder, MediathekItem item)
    {
        var title = item.Versions.Count > 0 ? Titles.Plain(item.Title) : item.Title;
        var topic = item.Topic;
        if (topic.Length > 0 && title.StartsWith(topic + ": ", StringComparison.OrdinalIgnoreCase))
        {
            title = title[(topic.Length + 2)..];
        }

        folder = Shelves.Plain(folder);
        var place = folder[(folder.IndexOf(':', StringComparison.Ordinal) + 1)..];
        var said = (folder.StartsWith("t:", StringComparison.Ordinal) || folder.StartsWith("s:", StringComparison.Ordinal)) && topic.StartsWith(place, StringComparison.OrdinalIgnoreCase);
        return said || topic.Length == 0 || title.Contains(topic, StringComparison.OrdinalIgnoreCase) ? title : title + " · " + topic;
    }

    private ChannelItemInfo ToInfo(string folder, MediathekItem item, int position)
    {
        var rough = item.ResolvedAt is null || item.Sources.Count == 0;
        if (rough != item.Rough.Contains(folder))
        {
            item.Rough = rough ? [.. item.Rough, folder] : [.. item.Rough.Where(f => f != folder)];
            _store.Save(item);
        }

        var date = DateTimeOffset.FromUnixTimeSeconds(item.Timestamp).UtcDateTime;
        return new ChannelItemInfo
        {
            Id = folder + "|" + item.Key,
            Name = NameOf(folder, item) + (item.Archived && folder != Shelves.Archive ? " · Archiv" : string.Empty),
            Overview = item.Description,
            Type = ChannelItemType.Media,
            MediaType = ChannelMediaType.Video,
            ContentType = ChannelMediaContentType.Clip,
            Studios = [Shelves.ChannelName(item.Channel)],
            Genres = [Kinds.GenreOf(item)],
            Tags = [.. Kinds.TagsOf(item, _store)],
            RunTimeTicks = item.Duration > 0 ? TimeSpan.FromSeconds(item.Duration).Ticks : null,
            PremiereDate = item.Timestamp > 0 ? date : null,
            ProductionYear = item.Timestamp > 0 ? date.Year : null,
            DateCreated = item.Timestamp > 0 ? date : null,
            // Only "Alle Treffer" is sorted by it.
            IndexNumber = Shelves.Plain(folder).StartsWith("q:", StringComparison.Ordinal) ? position : null,
            ImageUrl = item.Image ?? $"{_host.GetApiUrlForLocalAccess(allowHttps: false)}/Mediathek/Tile?id=i:{item.Key}",
            DateModified = item.ResolvedAt is { } at && at > PublishedSince() ? at : PublishedSince(),
            MediaSources = Sources(folder, item)
        };
    }

    private List<MediaSourceInfo> Sources(string folder, MediathekItem item, bool additional = false)
    {
        var sources = item.Sources;
        if (item.ResolvedAt is null || sources.Count == 0)
        {
            var url = item.UrlHd.Length > 0 ? item.UrlHd : item.UrlVideo;
            var hls = url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);
            var height = item.UrlHd.Length > 0 ? 1080 : 720;
            sources = [new StreamSource { Key = "list", Label = "Standard", Url = url, Container = hls ? "hls" : "mp4", Height = height, Width = height * 16 / 9 }];
        }

        // The first source is the one clients play by default.
        var limit = Plugin.Config.PreferredMaxHeight;
        var list = sources
            .OrderBy(s => s.Height <= limit ? 0 : 1)
            .Select((s, i) => ToSource(folder, item, s, i == 0 && !additional))
            .ToList();

        // The other editions follow, each in its best quality.
        foreach (var other in item.Versions.Select(_store.Get).OfType<MediathekItem>())
        {
            if (other.Sources.OrderBy(s => s.Height <= limit ? 0 : 1).FirstOrDefault() is { } best)
            {
                var source = ToSource(folder, other, best, false);
                source.Name = Titles.Name(other) + " · " + best.Label;
                list.Add(source);
            }
        }

        return list;
    }

    private MediaSourceInfo ToSource(string folder, MediathekItem item, StreamSource source, bool isDefault)
    {
        var hls = source.Container == "hls";
        var streams = source.Probed is { Count: > 0 }
            ? source.Probed.ToList()
            :
            [
                new MediaStream
                {
                    Type = MediaStreamType.Video, Index = 0, Codec = source.VideoCodec, Width = source.Width, Height = source.Height,
                    BitRate = source.Bitrate, RealFrameRate = source.FrameRate, AverageFrameRate = source.FrameRate, IsDefault = true,
                    PixelFormat = "yuv420p", BitDepth = 8, AspectRatio = "16:9", IsAVC = source.VideoCodec == "h264" && !hls,
                    Profile = source.VideoCodec switch { "h264" => "High", "hevc" => "Main", _ => "Profile 0" }
                },
                new MediaStream
                {
                    Type = MediaStreamType.Audio, Index = 1, Codec = source.AudioCodec, Channels = 2, ChannelLayout = "stereo",
                    SampleRate = 48000, Language = source.Language, IsDefault = true, Profile = source.AudioCodec == "aac" ? "LC" : null
                }
            ];

        var index = streams.Max(s => s.Index);
        foreach (var subtitle in item.Subtitles)
        {
            streams.Add(new MediaStream
            {
                Type = MediaStreamType.Subtitle, Index = ++index, Codec = "vtt", Language = subtitle.Language, IsForced = subtitle.Forced,
                IsExternal = true, Path = subtitle.Url, SupportsExternalStream = true
            });
        }

        return new MediaSourceInfo
        {
            // An empty id makes Jellyfin use the item's id, which marks the default version. The transcoder needs GUIDs.
            Id = isDefault ? null : (folder + "|" + item.Key + "|" + source.Key).GetMD5().ToString("N"),
            Name = source.Label,
            Path = source.Playlist is null ? source.Url : $"{_host.GetApiUrlForLocalAccess(allowHttps: false)}/Mediathek/Hls/{item.Key}/{source.Key}.m3u8",
            Protocol = MediaProtocol.Http,
            Container = source.Container,
            Size = source.Size,
            Bitrate = source.Bitrate,
            RunTimeTicks = item.Duration > 0 ? TimeSpan.FromSeconds(item.Duration).Ticks : null,
            VideoType = VideoType.VideoFile,
            IsRemote = true,
            SupportsDirectPlay = !hls,
            SupportsDirectStream = !hls,
            SupportsTranscoding = true,
            SupportsProbing = false,
            DefaultAudioStreamIndex = streams.FirstOrDefault(s => s.Type == MediaStreamType.Audio)?.Index,
            MediaStreams = streams
        };
    }
}
