using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediathek.Services;

/// <summary>Finds every available quality of an entry, including 4K files the film list does not know.</summary>
public partial class StreamResolver
{
    private const string Player = "android_native_6";
    private static readonly TimeSpan _fresh = TimeSpan.FromHours(6);
    private readonly IHttpClientFactory _http;
    private readonly IMediaEncoder _encoder;
    private readonly MediathekStore _store;
    private readonly ILogger<StreamResolver> _logger;
    private readonly ConcurrentDictionary<string, Lazy<Task>> _running = new(StringComparer.Ordinal);
    private static readonly AsyncLocal<bool> _urgent = new();
    private readonly SemaphoreSlim _slots = new(8);
    private readonly SemaphoreSlim _urgentSlots = new(6);
    private readonly SemaphoreSlim _pictures = new(10);
    private readonly SemaphoreSlim _tokenLock = new(1);
    private readonly Pace _zdfPace = new(24, 3);
    private readonly UhdIndex _uhd;
    private string? _zdfToken;
    private DateTimeOffset _zdfTokenExpires;

    /// <summary>Initializes a new instance of the <see cref="StreamResolver"/> class.</summary>
    /// <param name="http">HTTP client factory.</param>
    /// <param name="encoder">Media encoder, used for ffprobe.</param>
    /// <param name="store">Entry store.</param>
    /// <param name="uhd">What is known about 4K.</param>
    /// <param name="logger">Logger.</param>
    public StreamResolver(IHttpClientFactory http, IMediaEncoder encoder, MediathekStore store, UhdIndex uhd, ILogger<StreamResolver> logger)
    {
        _http = http;
        _encoder = encoder;
        _store = store;
        _logger = logger;
        _uhd = uhd;
    }

    /// <summary>Whether the streams of an entry are known and recent.</summary>
    /// <param name="item">The entry.</param>
    /// <returns>True when nothing has to be fetched.</returns>
    public static bool IsFresh(MediathekItem item) => item.ResolvedAt > DateTime.UtcNow - _fresh;

    /// <summary>Resolves an entry; concurrent calls share one lookup.</summary>
    /// <param name="item">The entry.</param>
    /// <param name="cancellationToken">Stops waiting; the lookup itself continues.</param>
    /// <param name="urgent">False for whole lists, which wait behind what someone opens.</param>
    /// <returns>A task.</returns>
    public async Task ResolveAsync(MediathekItem item, CancellationToken cancellationToken, bool urgent = true)
    {
        if (IsFresh(item))
        {
            return;
        }

        var task = _running.GetOrAdd(urgent ? "!" + item.Key : item.Key, _ => new Lazy<Task>(() => Task.Run(() => RunAsync(item, urgent), CancellationToken.None))).Value;
        await task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Resolves several entries, giving up waiting (not working) after a time limit.</summary>
    /// <param name="items">The entries.</param>
    /// <param name="limit">Time limit.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when all entries are resolved.</returns>
    public async Task<bool> ResolveManyAsync(IEnumerable<MediathekItem> items, TimeSpan limit, CancellationToken cancellationToken)
    {
        try
        {
            await Task.WhenAll(items.Select(i => ResolveAsync(i, CancellationToken.None, false))).WaitAsync(limit, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>Finds the picture of an entry without looking up its streams.</summary>
    /// <param name="item">The entry.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The address, or null.</returns>
    public async Task<string?> PictureAsync(MediathekItem item, CancellationToken cancellationToken)
    {
        if (item.Image is not null || IsFresh(item))
        {
            return item.Image;
        }

        if (ArteId().IsMatch(item.Website))
        {
            await ResolveAsync(item, cancellationToken, false).ConfigureAwait(false);
            return item.Image;
        }

        await _pictures.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            return item.Image ??= await FindImageAsync(item.Website, timeout.Token).ConfigureAwait(false);
        }
        finally
        {
            _pictures.Release();
        }
    }

    /// <summary>Whether a programme exists in 4K, with a single request, or none when it has been asked before.</summary>
    /// <param name="item">The entry.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The answer, or null when the broadcaster cannot be asked now.</returns>
    public async Task<bool?> HasUhdAsync(MediathekItem item, CancellationToken cancellationToken)
    {
        if (_uhd.Get(item) is { } known)
        {
            return known;
        }

        if (ZdfPath().Match(item.UrlVideo) is not { Success: true } zdf)
        {
            return false;
        }

        try
        {
            using var doc = await ZdfFilesAsync(zdf.Groups["site"].Value.ToLowerInvariant(), zdf.Groups["base"].Value, cancellationToken).ConfigureAwait(false);
            var uhd = Each(doc.RootElement, "priorityList").SelectMany(p => Each(p, "formitaeten")).SelectMany(f => Each(f, "qualities")).Any(q => Int(q, "highestVerticalResolution") >= 2160);
            _uhd.Set(item, uhd);
            return uhd;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            _uhd.Set(item, false);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return null;
        }
    }

    private async Task RunAsync(MediathekItem item, bool urgent)
    {
        var slots = urgent ? _urgentSlots : _slots;
        await slots.WaitAsync().ConfigureAwait(false);
        _urgent.Value = urgent;
        try
        {
            if (IsFresh(item))
            {
                return; // looked up for someone else meanwhile
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var ct = timeout.Token;
            var picture = item.Image is null && !ArteId().IsMatch(item.Website) ? FindImageAsync(item.Website, ct) : Task.FromResult<string?>(null);
            var found = new List<StreamSource>();
            var subtitles = new List<SubtitleSource>();
            var refused = false;
            try
            {
                if (item.UrlVideo.Contains("zdf", StringComparison.OrdinalIgnoreCase) && ZdfPath().Match(item.UrlVideo) is { Success: true } zdf)
                {
                    await AddZdfAsync(item, zdf.Groups["site"].Value.ToLowerInvariant(), zdf.Groups["base"].Value, found, subtitles, ct).ConfigureAwait(false);
                }
                else if (ArteId().Match(item.Website) is { Success: true } arte)
                {
                    await AddArteAsync(item, arte.Groups[1].Value, arte.Groups[2].Value, found, subtitles, ct).ConfigureAwait(false);
                }
                else if (item.Website.Contains("ardmediathek.de/", StringComparison.OrdinalIgnoreCase))
                {
                    await AddArdAsync(item, found, subtitles, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException or InvalidOperationException or KeyNotFoundException)
            {
                refused = ex is not HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone };
                _logger.LogInformation("Sender-API für \"{Title}\" ({Channel}) nicht nutzbar, verwende Filmliste: {Reason}", item.Title, item.Channel, ex.Message);
            }

            // The film list is always merged in: old programmes are often missing from the APIs.
            foreach (var (url, guess) in new[] { (item.UrlHd, 1080), (item.UrlVideo, 720), (item.UrlLow, 360) })
            {
                if (url.Length > 0)
                {
                    try
                    {
                        await AddUrlAsync(url, guess, found, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
                    {
                        _logger.LogDebug(ex, "Playlist {Url} nicht lesbar", url);
                    }
                }
            }

            var image = await picture.ConfigureAwait(false);
            item.Image ??= image;
            var sources = Rank(found);
            foreach (var source in sources.Where(s => s.Height > 1080 && s.Playlist is null))
            {
                await ProbeAsync(source, ct).ConfigureAwait(false);
            }

            foreach (var source in sources)
            {
                source.Label = Describe(source);
            }

            item.Sources = sources;
            item.Subtitles = subtitles.DistinctBy(s => s.Url).ToList();

            // Without the broadcaster's answer qualities may be missing, so ask again soon.
            item.ResolvedAt = refused ? DateTime.UtcNow - _fresh + TimeSpan.FromMinutes(3) : DateTime.UtcNow;
            if (sources.Exists(s => s.Height >= 2160))
            {
                _uhd.Set(item, true);
            }

            _store.Save(item);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Auflösen von {Title} fehlgeschlagen", item.Title);
        }
        finally
        {
            slots.Release();
            _running.TryRemove(urgent ? "!" + item.Key : item.Key, out _);
        }
    }

    /// <summary>Highest resolution first; at equal resolution the most widely playable codec first. Bitrate does not decide:
    /// ZDF's 4K HEVC file has a lower bitrate than its 1080p H.264 file.</summary>
    private static List<StreamSource> Rank(List<StreamSource> found)
    {
        var best = found
            .GroupBy(s => (s.Height, s.VideoCodec))
            .Select(g => g.OrderBy(s => s.Container == "hls" ? 1 : 0).First())
            .ToList();
        var top = best.Count == 0 ? 0 : best.Max(s => s.Height);
        var result = best
            .Where(s => s.Height >= Math.Min(top, s.VideoCodec == "vp9" ? 720 : 360)) // keep the version list readable
            .Where(s => s.Height > 1080 || s.VideoCodec != "hevc" || !best.Any(o => o.Height == s.Height && o.VideoCodec == "h264"))
            .OrderByDescending(s => s.Height)
            .ThenBy(s => s.VideoCodec switch { "h264" => 0, "hevc" => 1, _ => 2 })
            .ToList();
        foreach (var s in result)
        {
            s.Key = string.Create(CultureInfo.InvariantCulture, $"{s.Height}-{s.VideoCodec}");
        }

        return result;
    }

    private static string Describe(StreamSource s)
    {
        var res = s.Height >= 2160 ? "4K UHD" : string.Create(CultureInfo.InvariantCulture, $"{s.Height}p");
        var codec = s.VideoCodec switch { "h264" => "H.264", "hevc" => "HEVC", "vp9" => "WebM VP9", _ => s.VideoCodec.ToUpperInvariant() };
        return res + " " + codec + (s.Hdr ? " HDR" : string.Empty);
    }

    private async Task AddZdfAsync(MediathekItem item, string site, string baseName, List<StreamSource> found, List<SubtitleSource> subtitles, CancellationToken ct)
    {
        using var doc = await ZdfFilesAsync(site, baseName, ct).ConfigureAwait(false);
        var tracks = new List<(string Class, string Lang, StreamSource Source)>();
        foreach (var format in Each(doc.RootElement, "priorityList").SelectMany(p => Each(p, "formitaeten")))
        {
            foreach (var quality in Each(format, "qualities"))
            {
                if (!quality.TryGetProperty("audio", out var audio))
                {
                    continue;
                }

                foreach (var track in Each(audio, "tracks"))
                {
                    var uri = Str(track, "uri");
                    var ext = uri.EndsWith(".webm", StringComparison.OrdinalIgnoreCase) ? "webm" : uri.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? "mp4" : null;
                    if (ext is null)
                    {
                        continue; // HLS versions only repeat the direct files.
                    }

                    var mime = Str(quality, "mimeCodec");
                    var height = Int(quality, "highestVerticalResolution");
                    var type = Str(format, "type");
                    if (height == 0)
                    {
                        height = GuessHeight(uri, 540);
                    }

                    tracks.Add((Str(track, "class"), Str(track, "language"), new StreamSource
                    {
                        Url = uri.Replace("http://", "https://", StringComparison.Ordinal),
                        Container = ext,
                        VideoCodec = ext == "webm" ? "vp9" : type.Contains("h265", StringComparison.Ordinal) || mime.StartsWith("hvc", StringComparison.Ordinal) || mime.StartsWith("hev", StringComparison.Ordinal) ? "hevc" : "h264",
                        AudioCodec = ext == "webm" ? "opus" : "aac",
                        Language = Str(track, "language") is { Length: > 0 } l ? l : "deu",
                        Height = height,
                        Width = WidthOf(height),
                        Bitrate = GuessBitrate(uri)
                    }));
                }
            }
        }

        var wanted = item.Edition switch { Edition.AudioDescription => "ad", Edition.Original => "ot", _ => "main" };
        var chosen = tracks.Where(t => t.Class == wanted).ToList();
        if (chosen.Count == 0 && wanted == "main")
        {
            chosen = tracks.Where(t => t.Class != "ad").ToList();
        }

        if (wanted != "ot" && chosen.Any(t => t.Lang == "deu"))
        {
            chosen.RemoveAll(t => t.Lang != "deu");
        }

        found.AddRange(chosen.Select(t => t.Source));
        foreach (var caption in Each(doc.RootElement, "captions").Where(c => Str(c, "format") == "webvtt"))
        {
            subtitles.Add(new SubtitleSource { Url = Str(caption, "uri"), Language = Str(caption, "language") is { Length: > 0 } l ? l : "deu", Forced = Str(caption, "class") == "forced" });
        }
    }

    private async Task<JsonDocument> ZdfFilesAsync(string site, string baseName, CancellationToken ct)
    {
        string url;
        AuthenticationHeaderValue? auth = null;
        if (site.StartsWith("3sat", StringComparison.Ordinal))
        {
            url = $"https://tmd.3sat.de/tmd/2/{Player}/vod/ptmd/3sat/{baseName}";
        }
        else if (site.StartsWith("phoenix", StringComparison.Ordinal))
        {
            url = $"https://tmd.phoenix.de/tmd/2/{Player}/vod/ptmd/phoenix/{baseName}";
        }
        else
        {
            url = $"https://api.zdf.de/tmd/2/{Player}/vod/ptmd/mediathek/{baseName}";
            auth = AuthenticationHeaderValue.Parse("Bearer " + await ZdfTokenAsync(ct).ConfigureAwait(false));
        }

        // ZDF refuses all requests for a while when they come too quickly.
        await _zdfPace.WaitAsync(_urgent.Value, ct).ConfigureAwait(false);
        try
        {
            return await JsonAsync(url, auth, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            _zdfPace.Pause(TimeSpan.FromSeconds(45));
            throw;
        }
    }

    private async Task<string> ZdfTokenAsync(CancellationToken ct)
    {
        await _tokenLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_zdfToken is null || _zdfTokenExpires < DateTimeOffset.UtcNow.AddMinutes(5))
            {
                using var doc = await JsonAsync("https://zdf-prod-futura.zdf.de/mediathekV2/token", null, ct).ConfigureAwait(false);
                _zdfToken = Str(doc.RootElement, "token");
                _zdfTokenExpires = DateTimeOffset.FromUnixTimeSeconds(doc.RootElement.GetProperty("expires").GetInt64());
            }

            return _zdfToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task AddArdAsync(MediathekItem item, List<StreamSource> found, List<SubtitleSource> subtitles, CancellationToken ct)
    {
        var id = item.Website.TrimEnd('/').Split('/')[^1].Split('?')[0];
        using var doc = await JsonAsync($"https://api.ardmediathek.de/page-gateway/pages/ard/item/{Uri.EscapeDataString(id)}?embedded=false&mcV6=true", null, ct).ConfigureAwait(false);
        var widget = Each(doc.RootElement, "widgets").FirstOrDefault();
        if (widget.ValueKind != JsonValueKind.Object
            || !widget.TryGetProperty("mediaCollection", out var collection) || collection.ValueKind != JsonValueKind.Object
            || !collection.TryGetProperty("embedded", out var embedded) || embedded.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (widget.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.Object && Str(image, "src") is { Length: > 0 } src)
        {
            item.Image = src.Replace("{width}", "960", StringComparison.Ordinal);
        }

        var wantedStream = item.Edition == Edition.SignLanguage ? "sign-language" : "main";
        var wantedAudio = item.Edition == Edition.AudioDescription ? "audio-description" : "standard";
        foreach (var stream in Each(embedded, "streams").Where(s => Str(s, "kind") == wantedStream))
        {
            foreach (var media in Each(stream, "media"))
            {
                var audio = Each(media, "audios").FirstOrDefault();
                var kind = audio.ValueKind == JsonValueKind.Object ? Str(audio, "kind") : "standard";
                var language = audio.ValueKind == JsonValueKind.Object ? Str(audio, "languageCode") : "deu";
                var original = item.Edition == Edition.Original;
                if (kind != wantedAudio || (!original && language != "deu" && language.Length > 0) || (original && language == "deu"))
                {
                    continue;
                }

                var url = Str(media, "url");
                url = url.StartsWith("//", StringComparison.Ordinal) ? "https:" + url : url;
                var height = Int(media, "maxVResolutionPx");
                if (Str(media, "mimeType") != "video/mp4")
                {
                    // HLS is only worth reading when it goes beyond the direct files.
                    if (height > 1080)
                    {
                        await AddUrlAsync(url, height, found, ct).ConfigureAwait(false);
                    }

                    continue;
                }

                var codec = Str(media, "videoCodec");
                found.Add(new StreamSource
                {
                    Url = url,
                    VideoCodec = codec.Contains("265", StringComparison.Ordinal) || codec.Contains("HEVC", StringComparison.OrdinalIgnoreCase) ? "hevc" : "h264",
                    Height = height,
                    Width = Int(media, "maxHResolutionPx"),
                    Hdr = media.TryGetProperty("isHighDynamicRange", out var hdr) && hdr.ValueKind == JsonValueKind.True,
                    Language = language.Length > 0 ? language : "deu",
                    Bitrate = GuessBitrate(url),
                    FrameRate = FpsRegex().Match(url) is { Success: true } fps ? float.Parse(fps.Groups[1].Value, CultureInfo.InvariantCulture) : null
                });
            }
        }

        foreach (var subtitle in Each(embedded, "subtitles"))
        {
            foreach (var source in Each(subtitle, "sources").Where(s => Str(s, "kind") == "webvtt"))
            {
                subtitles.Add(new SubtitleSource { Url = Str(source, "url"), Language = Str(subtitle, "languageCode") is { Length: > 0 } l ? l : "deu" });
            }
        }
    }

    private async Task AddArteAsync(MediathekItem item, string language, string id, List<StreamSource> found, List<SubtitleSource> subtitles, CancellationToken ct)
    {
        // The film list URL names the language version (…_SQ_0_VA-STA_…); the player API uses the same codes.
        var version = ArteVersion().Match(item.UrlVideo) is { Success: true } m ? m.Groups[1].Value : null;
        using var doc = await JsonAsync($"https://api.arte.tv/api/player/v2/config/{language}/{id}", null, ct).ConfigureAwait(false);
        var attributes = doc.RootElement.GetProperty("data").GetProperty("attributes");
        if (attributes.TryGetProperty("metadata", out var metadata) && Each(metadata, "images").FirstOrDefault() is { ValueKind: JsonValueKind.Object } image)
        {
            item.Image = Str(image, "url");
        }

        foreach (var stream in Each(attributes, "streams"))
        {
            var info = Each(stream, "versions").FirstOrDefault();
            if (version is not null && info.ValueKind == JsonValueKind.Object
                && info.TryGetProperty("eStat", out var stat) && Str(stat, "ml5") == version)
            {
                var before = found.Count;
                await AddUrlAsync(Str(stream, "url"), 1080, found, ct, subtitles).ConfigureAwait(false);
                foreach (var source in found.Skip(before))
                {
                    source.Language = Str(info, "audioLanguage") is { Length: > 0 } l ? l : source.Language;
                }

                return;
            }
        }
    }

    /// <summary>Whether a request ended at a notice that the programme is not available in this country.</summary>
    /// <param name="address">Address after redirects.</param>
    /// <returns>True for a notice.</returns>
    public static bool IsBlocked(Uri? address) => address?.AbsolutePath.Contains("geoprotection", StringComparison.OrdinalIgnoreCase) == true;

    private async Task AddUrlAsync(string url, int guess, List<StreamSource> found, CancellationToken ct, List<SubtitleSource>? subtitles = null)
    {
        if (!url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            if (found.Any(s => s.Url == url))
            {
                return;
            }

            var webm = url.EndsWith(".webm", StringComparison.OrdinalIgnoreCase);
            var height = GuessHeight(url, guess);
            found.Add(new StreamSource
            {
                Url = url,
                Container = webm ? "webm" : "mp4",
                VideoCodec = webm ? "vp9" : "h264",
                AudioCodec = webm ? "opus" : "aac",
                Height = height,
                Width = WidthOf(height),
                Bitrate = GuessBitrate(url)
            });
            return;
        }

        // Akamai packages all qualities behind one master playlist; the film list only links single ones.
        var master = AkamaiIndex().Replace(url, "/master.m3u8");
        var (text, baseUri) = await TextAsync(master, ct).ConfigureAwait(false);
        if (text is null && master != url)
        {
            (text, baseUri) = await TextAsync(url, ct).ConfigureAwait(false);
        }

        // ORF answers abroad with a clip that only says so.
        if (text is null || IsBlocked(baseUri))
        {
            return;
        }

        if (HlsKey().IsMatch(text))
        {
            _logger.LogInformation("Verschlüsselte Playlist wird übersprungen: {Url}", url);
            return;
        }

        if (!text.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal))
        {
            var height = GuessHeight(url, guess);
            var bandwidth = OrfRate().Match(url) is { Success: true } b ? int.Parse(b.Groups[1].Value, CultureInfo.InvariantCulture) : (int?)null;
            found.Add(new StreamSource { Url = url, Container = "hls", Height = height, Width = WidthOf(height), Bitrate = bandwidth });
            return;
        }

        var variants = HlsMaster.Parse(text, baseUri!).ToList();
        if (variants.Count == 0)
        {
            var height = GuessHeight(url, guess);
            variants.Add(new StreamSource { Url = url, Container = "hls", Height = height, Width = WidthOf(height) });
        }

        found.AddRange(variants);

        if (subtitles is not null)
        {
            foreach (var (uri, language, forced) in HlsMaster.Subtitles(text, baseUri!))
            {
                var (playlist, playlistUri) = await TextAsync(uri.ToString(), ct).ConfigureAwait(false);
                var segments = playlist?.Split('\n', StringSplitOptions.TrimEntries).Where(l => l.Length > 0 && l[0] != '#').ToArray() ?? [];
                if (segments.Length == 1)
                {
                    subtitles.Add(new SubtitleSource { Url = new Uri(playlistUri!, segments[0]).ToString(), Language = language, Forced = forced });
                }
            }
        }
    }

    private async Task<string?> FindImageAsync(string website, CancellationToken ct)
    {
        if (!Uri.TryCreate(website, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            ct = timeout.Token;
            using var response = await _http.CreateClient(NamedClient.Default).GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buffer = new byte[512 * 1024];
            var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, ct).ConfigureAwait(false);
            var match = OgImage().Match(Encoding.UTF8.GetString(buffer, 0, length));
            var image = match.Success ? WebUtility.HtmlDecode(match.Groups[1].Value + match.Groups[2].Value) : null;
            return Uri.TryCreate(uri, image, out var absolute) && image is not null && !absolute.AbsolutePath.Contains("logo", StringComparison.OrdinalIgnoreCase) ? absolute.ToString() : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return null;
        }
    }

    private async Task ProbeAsync(StreamSource source, CancellationToken ct)
    {
        try
        {
            var info = await _encoder.GetMediaInfo(
                new MediaInfoRequest
                {
                    MediaType = DlnaProfileType.Video,
                    ExtractChapters = false,
                    MediaSource = new MediaSourceInfo { Path = source.Url, Protocol = MediaProtocol.Http, VideoType = VideoType.VideoFile, IsRemote = true }
                },
                ct).ConfigureAwait(false);
            var video = info.MediaStreams.FirstOrDefault(s => s.Type == MediaStreamType.Video);
            if (video is null)
            {
                return;
            }

            source.Probed = info.MediaStreams.Where(s => s.Type is MediaStreamType.Video or MediaStreamType.Audio).ToList();
            foreach (var stream in source.Probed)
            {
                stream.Title = null; // only names the muxer
                stream.Language = stream.Type == MediaStreamType.Audio ? source.Language : null;
            }

            source.Width = video.Width ?? source.Width;
            source.Height = video.Height ?? source.Height;
            source.FrameRate = video.RealFrameRate ?? source.FrameRate;
            source.Bitrate = info.Bitrate ?? source.Bitrate;
            source.Size = info.Size ?? source.Size;
            source.Hdr = video.VideoRange == Jellyfin.Data.Enums.VideoRange.HDR;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogInformation("ffprobe für {Url} fehlgeschlagen: {Reason}", source.Url, ex.Message);
        }
    }

    private async Task<JsonDocument> JsonAsync(string url, AuthenticationHeaderValue? auth, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (auth is not null)
        {
            request.Headers.TryAddWithoutValidation("Api-Auth", auth.ToString());
        }

        using var response = await _http.CreateClient(NamedClient.Default).SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _zdfToken = null;
        }

        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
    }

    private async Task<(string? Text, Uri? BaseUri)> TextAsync(string url, CancellationToken ct)
    {
        using var response = await _http.CreateClient(NamedClient.Default).GetAsync(new Uri(url), ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return (null, null);
        }

        var text = Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
        return text.StartsWith("#EXTM3U", StringComparison.Ordinal) ? (text, response.RequestMessage?.RequestUri ?? new Uri(url)) : (null, null);
    }

    private static IEnumerable<JsonElement> Each(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];

    private static string Str(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : string.Empty;

    private static int Int(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;

    private static int WidthOf(int height) => height * 16 / 9;

    private static int GuessHeight(string url, int fallback)
    {
        if (Resolution().Match(url) is { Success: true } r)
        {
            return int.Parse(r.Groups[1].Value, CultureInfo.InvariantCulture);
        }

        return ZdfProfile().Match(url) is not { Success: true } p ? fallback : p.Groups[1].Value switch
        {
            "72" => 2160,
            "37" or "61" or "19" => 1080,
            "36" or "15" or "18" => 720,
            "35" => 576,
            "13" or "17" => 540,
            "11" => 360,
            "9" or "16" => 270,
            _ => fallback
        };
    }

    private static int? GuessBitrate(string url)
        => BitrateRegex().Match(url) is { Success: true } m ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 1000 : null;

    [GeneratedRegex(@"/(?<site>zdf|3sat|phoenix)[^/]*/\d\d/\d\d/(?<base>[^/]+)/\d+/", RegexOptions.IgnoreCase)]
    private static partial Regex ZdfPath();

    [GeneratedRegex(@"arte\.tv/(\w\w)/videos/([\w-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex ArteId();

    [GeneratedRegex(@"_[A-Z]Q_\d_([A-Z][A-Z\[\]-]+)_\d+_")]
    private static partial Regex ArteVersion();

    [GeneratedRegex(@"/index-f\d+-v1-a1\.m3u8", RegexOptions.IgnoreCase)]
    private static partial Regex AkamaiIndex();

    [GeneratedRegex(@"#EXT-X-(?:SESSION-)?KEY:METHOD=(?!NONE)")]
    private static partial Regex HlsKey();

    [GeneratedRegex(@"chunklist_b(\d+)\.m3u8")]
    private static partial Regex OrfRate();

    [GeneratedRegex(@"\d{3,4}x(\d{3,4})(?!\d)")]
    private static partial Regex Resolution();

    [GeneratedRegex(@"k_p(\d+)v\d+\.")]
    private static partial Regex ZdfProfile();

    [GeneratedRegex(@"[-_](\d{3,5})k(?:bit)?[._]")]
    private static partial Regex BitrateRegex();

    [GeneratedRegex("property=\"og:image\"[^>]*?content=\"([^\"]+)\"|content=\"([^\"]+)\"[^>]*?property=\"og:image\"")]
    private static partial Regex OgImage();

    [GeneratedRegex(@"-(\d\d)p-")]
    private static partial Regex FpsRegex();
}
