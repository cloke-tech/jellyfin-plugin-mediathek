namespace Jellyfin.Plugin.Mediathek.Services;

/// <summary>A folder of the channel.</summary>
/// <param name="Id">Folder id.</param>
/// <param name="Name">Name shown.</param>
/// <param name="Request">What it lists; null when it holds other folders.</param>
public record Shelf(string Id, string Name, SearchRequest? Request);

/// <summary>The folders of the channel.</summary>
public static class Shelves
{
    /// <summary>Folder with the most recent hits.</summary>
    public const string Recent = "found";

    /// <summary>Folder with programmes that are no longer listed but still available.</summary>
    public const string Archive = "archive";

    /// <summary>Folder with one folder per broadcaster.</summary>
    public const string Channels = "senders";

    /// <summary>Folder with one folder per letter.</summary>
    public const string Letters = "az";

    /// <summary>Start of the ids of folders found by a search. Jellyfin knows one parent per item, so they cannot share the ids of the folders below the letters.</summary>
    public const string Found = Recent + "|";

    private const int Many = 500;

    // Every hit is asked for 4K one by one.
    private const int Few = 60;

    private static readonly Shelf[] _fixed =
    [
        new("cat:new", "Neu in den Mediatheken", new SearchRequest { MinMinutes = 25, Days = 3, Sort = "new", Limit = Many }),
        new("cat:film", "Filme", new SearchRequest { Text = "spielfilm", MinMinutes = 75, Sort = "new", Limit = Many }),
        new("cat:crime", "Krimis", new SearchRequest { Text = "krimi", MinMinutes = 40, Sort = "new", Limit = Many }),
        new("cat:docu", "Dokumentationen", new SearchRequest { Text = "doku", MinMinutes = 25, Sort = "new", Limit = Many }),
        new("cat:kids", "Für Kinder", new SearchRequest { Channels = ["KiKA", "ZDF-tivi"], MinMinutes = 5, Sort = "new", Limit = Many }),
        new("cat:uhd", "In 4K", new SearchRequest { Uhd = true, Limit = Few })
    ];

    /// <summary>Gets the folders on the first level.</summary>
    /// <returns>The folders.</returns>
    public static IEnumerable<Shelf> Root()
        => _fixed
            .Concat(PluginConfiguration.Lines(Plugin.Config.SavedSearches).Distinct().Select(q => Find("s:" + q)!))
            .Append(new Shelf(Letters, "Sendungen A–Z", null))
            .Append(new Shelf(Channels, "Sender", null))
            .Append(new Shelf(Archive, "Archiv", null))
            .Append(new Shelf(Recent, "Zuletzt gesucht", null));

    /// <summary>Gets the id without the mark of a search.</summary>
    /// <param name="id">Folder id.</param>
    /// <returns>The plain id.</returns>
    public static string Plain(string id) => id.StartsWith(Found, StringComparison.Ordinal) ? id[Found.Length..] : id;

    /// <summary>Gets a folder.</summary>
    /// <param name="id">Folder id.</param>
    /// <returns>The folder, or null.</returns>
    public static Shelf? Find(string id)
    {
        if (id.StartsWith(Found, StringComparison.Ordinal))
        {
            return Find(Plain(id)) is { } plain ? plain with { Id = id } : null;
        }

        var value = id[(id.IndexOf(':', StringComparison.Ordinal) + 1)..];
        return id switch
        {
            Recent => new Shelf(id, "Zuletzt gesucht", null),
            Archive => new Shelf(id, "Archiv", null),
            Channels => new Shelf(id, "Sender", null),
            Letters => new Shelf(id, "Sendungen A–Z", null),
            _ when id.StartsWith("cat:", StringComparison.Ordinal) => Array.Find(_fixed, s => s.Id == id),
            _ when id.StartsWith("s:", StringComparison.Ordinal) => new Shelf(id, value, new SearchRequest { Text = value, MinMinutes = 10, Sort = "new", Limit = SearchRequest.All }),
            _ when id.StartsWith("c:", StringComparison.Ordinal) => new Shelf(id, ChannelName(value), new SearchRequest { Channels = [value], MinMinutes = 10, Sort = "new", Limit = Many }),
            _ when id.StartsWith("t:", StringComparison.Ordinal) => new Shelf(id, value, new SearchRequest { Topic = value, Sort = "new", Limit = SearchRequest.All }),
            _ when id.StartsWith("q:", StringComparison.Ordinal) => new Shelf(id, "Alle Treffer: " + value, new SearchRequest { Text = value, Limit = SearchRequest.All }),
            _ when id.StartsWith("l:", StringComparison.Ordinal) => new Shelf(id, value == "0" ? "0–9" : value, null),
            _ => null
        };
    }

    /// <summary>Gets the usual spelling of a broadcaster.</summary>
    /// <param name="channel">Name in the film list.</param>
    /// <returns>The name.</returns>
    public static string ChannelName(string channel) => channel switch { "ARTE.DE" => "arte", "3Sat" => "3sat", "PHOENIX" => "phoenix", "RBB" => "rbb", "HR" => "hr", _ => channel };
}
