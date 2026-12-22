using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Claims;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Mediathek.Services;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Mediathek.Api;

/// <summary>What the channel, the details page and the settings need.</summary>
[ApiController]
[Authorize]
[Route("Mediathek")]
public class MediathekController : ControllerBase
{
    private static readonly ConcurrentDictionary<string, (DateTime Expires, string Key, string Source, string? Job)> _tickets = new(StringComparer.Ordinal);
    private readonly SearchService _search;
    private readonly Vocabulary _vocabulary;
    private readonly UhdIndex _uhd;
    private readonly MediathekStore _store;
    private readonly StreamResolver _resolver;
    private readonly ItemPublisher _publisher;
    private readonly DownloadService _downloads;
    private readonly IUserManager _users;
    private readonly IServerApplicationHost _host;
    private readonly IHttpClientFactory _http;
    private readonly TileMaker _tiles;
    private readonly ILibraryManager _library;
    private readonly MediaBrowser.Controller.MediaEncoding.IMediaEncoder _encoder;

    /// <summary>Initializes a new instance of the <see cref="MediathekController"/> class.</summary>
    /// <param name="search">Search.</param>
    /// <param name="vocabulary">Known programmes.</param>
    /// <param name="uhd">What is known about 4K.</param>
    /// <param name="store">Entry store.</param>
    /// <param name="resolver">Stream resolver.</param>
    /// <param name="publisher">Item publisher.</param>
    /// <param name="downloads">Download service.</param>
    /// <param name="users">User manager.</param>
    /// <param name="host">Server host.</param>
    /// <param name="http">HTTP client factory.</param>
    /// <param name="library">Library manager.</param>
    /// <param name="tiles">Folder pictures.</param>
    /// <param name="encoder">Media encoder.</param>
    public MediathekController(SearchService search, Vocabulary vocabulary, UhdIndex uhd, MediathekStore store, StreamResolver resolver, ItemPublisher publisher, DownloadService downloads, IUserManager users, IServerApplicationHost host, IHttpClientFactory http, ILibraryManager library, TileMaker tiles, MediaBrowser.Controller.MediaEncoding.IMediaEncoder encoder)
    {
        _search = search;
        _vocabulary = vocabulary;
        _uhd = uhd;
        _store = store;
        _resolver = resolver;
        _publisher = publisher;
        _downloads = downloads;
        _users = users;
        _host = host;
        _http = http;
        _tiles = tiles;
        _library = library;
        _encoder = encoder;
    }

    private Guid UserId => Guid.TryParse(User.FindFirstValue("Jellyfin-UserId"), out var id) ? id : Guid.Empty;

    private bool IsAdmin => User.IsInRole("Administrator");

    private bool MaySave => IsAdmin
        || (Guid.TryParse(User.FindFirstValue("Jellyfin-UserId"), out var id) && id != Guid.Empty && _users.GetUserById(id)?.HasPermission(PermissionKind.EnableContentDownloading) == true);

    private bool MaySaveOnServer => IsAdmin || (MaySave && !Plugin.Config.ServerDownloadAdminOnly);

    /// <summary>The script that adds "Speichern" to the details page of Jellyfin's web client.</summary>
    /// <returns>JavaScript.</returns>
    [HttpGet("Embed.js")]
    [AllowAnonymous]
    public ActionResult Embed()
    {
        using var reader = new StreamReader(GetType().Assembly.GetManifestResourceStream("Jellyfin.Plugin.Mediathek.Web.embed.js")!);
        Response.Headers.CacheControl = "no-cache";
        return Content(reader.ReadToEnd(), "text/javascript; charset=utf-8");
    }

    /// <summary>The picture of a channel folder.</summary>
    /// <param name="id">Folder id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A JPEG.</returns>
    [HttpGet("Tile")]
    [AllowAnonymous]
    public async Task<ActionResult> Tile([FromQuery] string id, CancellationToken cancellationToken)
    {
        if (id is not null && id.StartsWith("i:", StringComparison.Ordinal))
        {
            if (_store.Get(id[2..]) is not { } item)
            {
                return NotFound();
            }

            // Pictures of long lists are looked up when a client shows them.
            try
            {
                if (await _resolver.PictureAsync(item, cancellationToken).ConfigureAwait(false) is { Length: > 0 } url)
                {
                    return Redirect(url);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                // drawn instead
            }

            return File(TileMaker.Draw(item), "image/jpeg");
        }

        // Read by the server itself, which has no login; only folders that exist are drawn.
        var known = id is not null && (Shelves.Root().Any(s => s.Id == id)
            || (id.StartsWith("c:", StringComparison.Ordinal) && PluginConfiguration.Lines(Plugin.Config.BrowseChannels).Contains(id[2..]))
            || (id.StartsWith("l:", StringComparison.Ordinal) && id.Length == 3)
            || (id.StartsWith("t:", StringComparison.Ordinal) && id.Length < 80));
        var found = id is null ? null : _store.RecentFolders().FirstOrDefault(f => f.Id == id);
        known |= found is not null;
        if (!known || Shelves.Find(id!) is not { } shelf)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "max-age=86400";
        return File(await _tiles.DrawAsync(shelf, found is null ? null : _store.Get(found.Picture), cancellationToken).ConfigureAwait(false), "image/jpeg");
    }

    /// <summary>Lists the programmes that start with a letter.</summary>
    /// <param name="letter">The letter, or 0 for the rest.</param>
    /// <returns>Names.</returns>
    [HttpGet("Topics")]
    public ActionResult Topics([FromQuery] string? letter) => Ok(_vocabulary.Topics(letter is { Length: 1 } ? letter.ToUpperInvariant() : "A"));

    /// <summary>Gets what belongs to a Jellyfin item.</summary>
    /// <param name="id">Jellyfin item id.</param>
    /// <returns>The entry with its editions; without a key for items of the library.</returns>
    [HttpGet("Native/{id:guid}")]
    public ActionResult Native([FromRoute] Guid id)
    {
        var video = _library.GetItemById(VersionsFilter.OwnerOf(id));
        if (video is null || video.ChannelId != _publisher.ChannelId || (UserId != Guid.Empty && _users.GetUserById(UserId) is { } user && !video.IsVisible(user))
            || _store.Get(Channel.MediathekChannel.KeyOf(video.ExternalId) ?? string.Empty) is not { } item)
        {
            return Ok(new { });
        }

        return Ok(new
        {
            key = item.Key,
            canSave = MaySave,
            canSaveOnServer = MaySaveOnServer,
            hasDownloadPath = Plugin.Config.DownloadPath.Length > 0,
            versions = item.Versions.Select(_store.Get).OfType<MediathekItem>().Prepend(item).Select(i => new { key = i.Key, name = Titles.Name(i) })
        });
    }

    /// <summary>What the current user may do.</summary>
    /// <returns>The permissions.</returns>
    [HttpGet("Status")]
    public ActionResult Status()
    {
        _ = _vocabulary.RefreshAsync();
        var known = _vocabulary.Channels;
        return Ok(new
        {
            serverId = _host.SystemId,
            channelId = _publisher.ChannelId.ToString("N"),
            isAdmin = IsAdmin,
            canSave = MaySave,
            canSaveOnServer = MaySaveOnServer,
            hasDownloadPath = Plugin.Config.DownloadPath.Length > 0,
            channels = known.Count > 0 ? known : PluginConfiguration.Lines(Plugin.Config.BrowseChannels)
        });
    }

    /// <summary>Searches.</summary>
    /// <param name="q">Text.</param>
    /// <param name="topic">Exact programme name.</param>
    /// <param name="channels">Broadcasters, separated by commas.</param>
    /// <param name="min">Minimum length in minutes.</param>
    /// <param name="max">Maximum length in minutes.</param>
    /// <param name="days">Greatest age in days.</param>
    /// <param name="sort">relevance, new, old, long or short.</param>
    /// <param name="edition">ad, sign, original or subtitles.</param>
    /// <param name="uhd">Whether only 4K is wanted.</param>
    /// <param name="offset">Position to continue at.</param>
    /// <param name="limit">Page size.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A page of programmes.</returns>
    [HttpGet("Search")]
    public async Task<ActionResult> Search(
        [FromQuery] string? q,
        [FromQuery] string? topic,
        [FromQuery] string? channels,
        [FromQuery] int min,
        [FromQuery] int max,
        [FromQuery] int days,
        [FromQuery] string? sort,
        [FromQuery] string? edition,
        [FromQuery] bool uhd,
        [FromQuery] int offset,
        [FromQuery] int limit = 24,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var request = new SearchRequest
            {
                Text = q ?? string.Empty,
                Topic = topic ?? string.Empty,
                Channels = (channels ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                MinMinutes = Math.Clamp(min, 0, 1000),
                MaxMinutes = Math.Clamp(max, 0, 1000),
                Days = Math.Clamp(days, 0, 20000),
                Sort = sort is "new" or "old" or "long" or "short" ? sort : "relevance",
                Edition = edition ?? string.Empty,
                Uhd = uhd,
                Offset = offset,
                Limit = Math.Min(limit, 100)
            };
            var r = await _search.SearchAsync(request, cancellationToken).ConfigureAwait(false);
            return Ok(new { total = r.Total, complete = r.Complete, next = r.Next, corrected = r.Corrected, suggestion = r.Suggestion, inDescription = r.InDescription, items = r.Groups.Select(Dto) });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new EmptyResult();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "MediathekViewWeb antwortet gerade nicht. Bitte versuche es gleich noch einmal." });
        }
    }

    /// <summary>Suggests programmes while typing.</summary>
    /// <param name="q">What has been typed.</param>
    /// <returns>Names.</returns>
    [HttpGet("Suggest")]
    public ActionResult Suggest([FromQuery] string? q) => Ok(_vocabulary.Suggest(q ?? string.Empty, 8));

    /// <summary>Gets an entry with all its qualities.</summary>
    /// <param name="key">Entry key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The entry.</returns>
    [HttpGet("Items/{key}")]
    public async Task<ActionResult> Item([FromRoute] string key, CancellationToken cancellationToken)
    {
        if (_store.Get(key) is not { } item)
        {
            return NotFound();
        }

        try
        {
            await _resolver.ResolveAsync(item, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new EmptyResult(); // the visitor has already moved on
        }

        return Ok(Dto(item));
    }

    /// <summary>Gets only the picture of an entry.</summary>
    /// <param name="key">Entry key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The address of the picture.</returns>
    [HttpGet("Items/{key}/Picture")]
    public async Task<ActionResult> Picture([FromRoute] string key, CancellationToken cancellationToken)
    {
        if (_store.Get(key) is not { } item)
        {
            return NotFound();
        }

        try
        {
            // Old entries often have a dead page, while that of another edition still works.
            foreach (var edition in item.Versions.Select(_store.Get).OfType<MediathekItem>().Prepend(item))
            {
                item.Image ??= await _resolver.PictureAsync(edition, cancellationToken).ConfigureAwait(false);
            }

            return Ok(new { image = item.Image });
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException)
        {
            return Ok(new { });
        }
    }

    /// <summary>Makes an entry playable in Jellyfin.</summary>
    /// <param name="key">Entry key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The Jellyfin item id.</returns>
    [HttpPost("Items/{key}/Play")]
    public async Task<ActionResult> Play([FromRoute] string key, CancellationToken cancellationToken)
    {
        if (_store.Get(key) is not { } item)
        {
            return NotFound();
        }

        await _resolver.ResolveAsync(item, cancellationToken).ConfigureAwait(false);
        if (item.Sources.Count == 0)
        {
            return Conflict(new { error = "Für diese Sendung gibt es keinen abspielbaren Stream. Sie ist abgelaufen oder in deinem Land gesperrt." });
        }

        var ids = await _publisher.PublishAsync([item], [], cancellationToken).ConfigureAwait(false);
        return ids.TryGetValue(key, out var id) ? Ok(new { itemId = id.ToString("N"), serverId = _host.SystemId }) : NotFound();
    }

    /// <summary>Downloads an entry to the server.</summary>
    /// <param name="key">Entry key.</param>
    /// <param name="source">Quality key.</param>
    /// <param name="logo">Whether to remove the broadcaster's logo.</param>
    /// <param name="bars">Whether to cut off black bars.</param>
    /// <returns>The job.</returns>
    [HttpPost("Items/{key}/Download")]
    public ActionResult Download([FromRoute] string key, [FromQuery] string source, [FromQuery] bool logo, [FromQuery] bool bars)
    {
        if (!MaySaveOnServer)
        {
            return Forbid();
        }

        if (Find(key, source) is not { } found)
        {
            return NotFound();
        }

        try
        {
            return Ok(_downloads.Enqueue(found.Item, found.Source, logo, bars, UserId));
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }
    }

    /// <summary>Creates a temporary link to save a file on the user's own device. Files that need work are prepared on the server first.</summary>
    /// <param name="key">Entry key.</param>
    /// <param name="source">Quality key.</param>
    /// <param name="logo">Whether to remove the broadcaster's logo.</param>
    /// <param name="bars">Whether to cut off black bars.</param>
    /// <returns>The link, or the job that prepares the file.</returns>
    [HttpPost("Items/{key}/Link")]
    public ActionResult Link([FromRoute] string key, [FromQuery] string source, [FromQuery] bool logo, [FromQuery] bool bars)
    {
        if (!MaySave)
        {
            return Forbid();
        }

        if (Find(key, source) is not { } found)
        {
            return NotFound();
        }

        if (logo || bars || found.Source.Container == "hls")
        {
            try
            {
                return Ok(new { job = _downloads.Prepare(found.Item, found.Source, logo, bars, UserId).Id });
            }
            catch (InvalidOperationException ex)
            {
                return Conflict(new { error = ex.Message });
            }
        }

        return Ok(new { url = Ticket(key, source, null) });
    }

    /// <summary>Creates a temporary link to a file prepared on the server.</summary>
    /// <param name="id">Job id.</param>
    /// <returns>The link.</returns>
    [HttpPost("Downloads/{id}/Link")]
    public ActionResult JobLink([FromRoute] string id)
        => _downloads.Get(id) is { ForDevice: true, State: "done" } job && job.Owner == UserId && MaySave ? Ok(new { url = Ticket(string.Empty, string.Empty, id) }) : NotFound();

    internal static string Ticket(string key, string source, string? job)
    {
        foreach (var old in _tickets.Where(t => t.Value.Expires < DateTime.UtcNow))
        {
            _tickets.TryRemove(old);
        }

        var ticket = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
        _tickets[ticket] = (DateTime.UtcNow.AddHours(12), key, source, job);
        return "Mediathek/File/" + ticket;
    }

    /// <summary>Passes a file through as a browser download; supports resuming.</summary>
    /// <param name="ticket">The ticket from <see cref="Link"/>.</param>
    /// <returns>The file.</returns>
    [HttpGet("File/{ticket}")]
    [AllowAnonymous]
    public async Task<ActionResult> SaveFile([FromRoute] string ticket)
    {
        if (!_tickets.TryGetValue(ticket, out var t) || t.Expires < DateTime.UtcNow)
        {
            return NotFound();
        }

        if (t.Job is not null)
        {
            return _downloads.Get(t.Job) is { State: "done" } job && System.IO.File.Exists(job.File)
                ? PhysicalFile(job.File, job.File.EndsWith(".mp4", StringComparison.Ordinal) ? "video/mp4" : "application/octet-stream", Path.GetFileName(job.File), true)
                : NotFound();
        }

        if (Find(t.Key, t.Source) is not { } found)
        {
            return NotFound();
        }

        var ct = HttpContext.RequestAborted;
        if (found.Source.Container == "hls")
        {
            await SendStreamAsync(found.Item, found.Source, ct).ConfigureAwait(false);
            return new EmptyResult();
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, found.Source.Url);
        if (RangeHeaderValue.TryParse(Request.Headers.Range, out var range))
        {
            request.Headers.Range = range;
        }

        using var response = await _http.CreateClient(NamedClient.Default).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        Response.StatusCode = (int)response.StatusCode;
        if (!response.IsSuccessStatusCode)
        {
            return new EmptyResult();
        }

        Response.ContentType = found.Source.Container == "webm" ? "video/webm" : "video/mp4";
        Response.ContentLength = response.Content.Headers.ContentLength;
        Response.Headers.AcceptRanges = "bytes";
        if (response.Content.Headers.ContentRange is { } contentRange)
        {
            Response.Headers.ContentRange = contentRange.ToString();
        }

        var disposition = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName(DownloadService.FileName(found.Item, found.Source));
        Response.Headers.ContentDisposition = disposition.ToString();
        try
        {
            await response.Content.CopyToAsync(Response.Body, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException)
        {
            HttpContext.Abort();
        }

        return new EmptyResult();
    }

    /// <summary>Joins a segmented stream to one file while it is being sent; picture and sound stay as they are.</summary>
    private async Task SendStreamAsync(MediathekItem item, StreamSource source, CancellationToken ct)
    {
        var input = source.Playlist is null ? source.Url : $"{_host.GetApiUrlForLocalAccess(allowHttps: false)}/Mediathek/Hls/{item.Key}/{source.Key}.m3u8";
        var start = new System.Diagnostics.ProcessStartInfo(_encoder.EncoderPath) { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var arg in new[]
        {
            "-hide_banner", "-loglevel", "quiet", "-nostdin", "-protocol_whitelist", "http,https,tcp,tls,crypto", "-i", input,
            "-map", "0:v:0", "-map", "0:a:0?", "-c", "copy", "-movflags", "frag_keyframe+empty_moov+default_base_moof", "-f", "mp4", "pipe:1"
        })
        {
            start.ArgumentList.Add(arg);
        }

        using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("ffmpeg startet nicht.");
        try
        {
            var buffer = new byte[1 << 17];
            var count = await process.StandardOutput.BaseStream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (count == 0)
            {
                Response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }

            Response.ContentType = "video/mp4";
            var disposition = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue("attachment");
            disposition.SetHttpFileName(DownloadService.FileName(item, source));
            Response.Headers.ContentDisposition = disposition.ToString();
            while (count > 0)
            {
                await Response.Body.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                count = await process.StandardOutput.BaseStream.ReadAsync(buffer, ct).ConfigureAwait(false);
            }

            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                HttpContext.Abort(); // so that the browser does not take half a film for a whole one
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            HttpContext.Abort();
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(true);
            }
        }
    }

    /// <summary>Lists the downloads.</summary>
    /// <returns>The jobs.</returns>
    [HttpGet("Downloads")]
    public ActionResult Downloads() => Ok(_downloads.Jobs.Where(Visible));

    private bool Visible(DownloadJob job) => job.ForDevice ? job.Owner == UserId : MaySaveOnServer;

    /// <summary>Cancels a download or removes a finished one from the list.</summary>
    /// <param name="id">Job id.</param>
    /// <returns>Nothing.</returns>
    [HttpDelete("Downloads/{id}")]
    public ActionResult Cancel([FromRoute] string id) => _downloads.Get(id) is { } job && Visible(job) && _downloads.Remove(id) ? NoContent() : NotFound();

    /// <summary>Playlist with one quality and its sound, read by Jellyfin's ffmpeg. Only contains public addresses.</summary>
    /// <param name="key">Entry key.</param>
    /// <param name="source">Quality key.</param>
    /// <returns>The playlist.</returns>
    [HttpGet("Hls/{key}/{source}.m3u8")]
    [AllowAnonymous]
    public ActionResult Hls([FromRoute] string key, [FromRoute] string source)
        => Find(key, source)?.Source.Playlist is { } text ? Content(text, "application/vnd.apple.mpegurl") : NotFound();

    private object Dto(MediathekGroup g) => new
    {
        key = g.Main.Key,
        channel = g.Main.Channel,
        topic = g.Main.Topic,
        title = Titles.Plain(g.Main.Title),
        description = g.Main.Description,
        timestamp = g.Main.Timestamp,
        duration = g.Main.Duration,
        website = g.Main.Website,
        image = g.Main.Image,
        uhd = _uhd.Get(g.Main) == true,
        subtitles = g.Items.Exists(i => i.HasSubtitles || i.Subtitles.Count > 0),
        versions = g.Items.Select(i => new { key = i.Key, name = Titles.Name(i), edition = i.Edition.ToString() })
    };

    private static object Dto(MediathekItem i) => new
    {
        key = i.Key,
        image = i.Image,
        description = i.Description,
        website = i.Website,
        subtitles = i.Subtitles.Select(s => new { language = s.Language, forced = s.Forced }),
        sources = i.Sources.Select(s => new { key = s.Key, label = s.Label, height = s.Height, container = s.Container, size = s.Size, hdr = s.Hdr })
    };

    private (MediathekItem Item, StreamSource Source)? Find(string key, string source)
        => _store.Get(key) is { } item && item.Sources.FirstOrDefault(s => s.Key == source) is { } found ? (item, found) : null;
}
