using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MediaBrowser.Common.Net;

namespace Jellyfin.Plugin.Mediathek.Services;

/// <summary>Searches all public broadcasters through MediathekViewWeb.</summary>
public class MediathekClient
{
    private const string Endpoint = "https://mediathekviewweb.de/api/query";

    /// <summary>Entries per request, the most the API allows.</summary>
    public const int PageSize = 1000;

    /// <summary>The API does not list anything beyond this offset.</summary>
    public const int MaxOffset = 10000;

    private readonly IHttpClientFactory _http;

    /// <summary>Initializes a new instance of the <see cref="MediathekClient"/> class.</summary>
    /// <param name="http">HTTP client factory.</param>
    public MediathekClient(IHttpClientFactory http)
    {
        _http = http;
    }

    /// <summary>Gets one page of the film list.</summary>
    /// <param name="query">What to look for.</param>
    /// <param name="offset">Offset.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The entries as listed; they are not yet known to the store.</returns>
    public async Task<ListPage> QueryAsync(ListQuery query, int offset, CancellationToken cancellationToken)
    {
        var queries = new List<object>();
        if (query.Text.Length > 0)
        {
            queries.Add(new { fields = query.Fields, query = query.Text });
        }

        // Several queries on the same field are alternatives.
        queries.AddRange(query.Channels.Select(c => new { fields = new[] { "channel" }, query = c }));
        var body = new Dictionary<string, object>
        {
            ["queries"] = queries,
            // Many programmes are online days before they are broadcast, whole seasons included.
            ["future"] = true,
            ["offset"] = offset,
            ["size"] = PageSize
        };
        if (query.SortBy is not null)
        {
            body["sortBy"] = query.SortBy;
            body["sortOrder"] = query.Ascending ? "asc" : "desc";
        }

        if (query.MinSeconds > 0)
        {
            body["duration_min"] = query.MinSeconds;
        }

        if (query.MaxSeconds > 0)
        {
            body["duration_max"] = query.MaxSeconds;
        }

        // The API only accepts text/plain.
        var json = JsonSerializer.Serialize(body);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var content = new StringContent(json, Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        using var response = await _http.CreateClient(NamedClient.Default).PostAsync(new Uri(Endpoint), content, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false), default, timeout.Token).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
        {
            throw new HttpRequestException("MediathekViewWeb: " + (doc.RootElement.TryGetProperty("err", out var err) ? err.ToString() : "unerwartete Antwort"));
        }

        var rows = result.GetProperty("results");
        return new ListPage(result.GetProperty("queryInfo").GetProperty("totalResults").GetInt32(), rows.GetArrayLength(), [.. rows.EnumerateArray().Select(Map).Where(i => i.UrlVideo.Length > 0)]);
    }

    private static MediathekItem Map(JsonElement row)
    {
        var item = new MediathekItem
        {
            Channel = Text(row, "channel"),
            Topic = Text(row, "topic"),
            Title = Text(row, "title"),
            Description = Text(row, "description"),
            Timestamp = Number(row, "timestamp"),
            Duration = (int)Number(row, "duration"),
            Website = Text(row, "url_website"),
            UrlVideo = Url(row, "url_video"),
            UrlLow = Url(row, "url_video_low"),
            UrlHd = Url(row, "url_video_hd"),
            HasSubtitles = Url(row, "url_subtitle").Length > 0
        };

        // The API's own id changes with every new film list, so derive one from the content.
        var identity = $"{item.Channel}|{item.Title}|{item.UrlVideo}";
        item.Key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..20];
        return item;
    }

    private static string Text(JsonElement row, string name)
        => row.TryGetProperty(name, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString()! : v.ValueKind == JsonValueKind.Null ? string.Empty : v.ToString()) : string.Empty;

    private static string Url(JsonElement row, string name)
    {
        var value = Text(row, name);
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) ? value : string.Empty;
    }

    private static long Number(JsonElement row, string name)
        => long.TryParse(Text(row, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
}

/// <summary>A request to the film list.</summary>
/// <param name="Text">Words that must all occur; may be empty.</param>
/// <param name="Fields">The fields searched for the words.</param>
/// <param name="Channels">Broadcasters; the API also returns similar names.</param>
/// <param name="SortBy">timestamp, duration or null for relevance.</param>
/// <param name="Ascending">Sort order.</param>
/// <param name="MinSeconds">Minimum length.</param>
/// <param name="MaxSeconds">Maximum length.</param>
public record ListQuery(string Text, string[] Fields, IReadOnlyCollection<string> Channels, string? SortBy, bool Ascending = false, int MinSeconds = 0, int MaxSeconds = 0);

/// <summary>A page of the film list.</summary>
/// <param name="Total">Total hits.</param>
/// <param name="Rows">Rows delivered, including unusable ones.</param>
/// <param name="Items">The entries.</param>
public record ListPage(int Total, int Rows, IReadOnlyList<MediathekItem> Items);
