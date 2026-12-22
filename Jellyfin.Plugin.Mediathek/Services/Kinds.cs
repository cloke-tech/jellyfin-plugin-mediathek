using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Mediathek.Services;

/// <summary>Genres and tags; Jellyfin's own filter dialog offers them.</summary>
public static partial class Kinds
{
    /// <summary>Guesses the genre; the film list has none.</summary>
    /// <param name="item">The entry.</param>
    /// <returns>The genre.</returns>
    public static string GenreOf(MediathekItem item)
    {
        var text = item.Topic + " " + item.Title;
        return item.Channel is "KiKA" or "ZDF-tivi" ? "Kinder"
            : NewsRegex().IsMatch(text) ? "Nachrichten"
            : CrimeRegex().IsMatch(text) ? "Krimi"
            : DocuRegex().IsMatch(text) ? "Dokumentation"
            : SportRegex().IsMatch(text) ? "Sport"
            : MusicRegex().IsMatch(text) ? "Musik"
            : FilmRegex().IsMatch(text) || (item.Duration >= 4500 && item.Duration < 10800) ? "Film"
            : "Sendung";
    }

    /// <summary>Gets broadcaster, length and editions.</summary>
    /// <param name="item">The entry.</param>
    /// <param name="store">Entry store.</param>
    /// <returns>The tags.</returns>
    public static IEnumerable<string> TagsOf(MediathekItem item, MediathekStore store)
    {
        if (item.Archived)
        {
            yield return "Archiv";
        }

        yield return "Sender: " + Shelves.ChannelName(item.Channel);
        yield return "Länge: " + (item.Duration switch { < 900 => "bis 15 Min.", < 2400 => "15 bis 40 Min.", < 4500 => "40 bis 75 Min.", _ => "ab 75 Min." });
        var all = item.Versions.Select(store.Get).OfType<MediathekItem>().Prepend(item).ToList();
        if (all.Exists(i => i.HasSubtitles || i.Subtitles.Count > 0 || i.Edition == Edition.Subtitled))
        {
            yield return "Mit Untertiteln";
        }

        if (all.Exists(i => i.Edition == Edition.AudioDescription))
        {
            yield return "Mit Audiodeskription";
        }

        if (all.Exists(i => i.Edition == Edition.SignLanguage))
        {
            yield return "Mit Gebärdensprache";
        }

        if (all.Exists(i => i.Edition == Edition.Original))
        {
            yield return "Mit Originalversion";
        }

        if (item.Sources.Exists(s => s.Height >= 2160))
        {
            yield return "4K";
        }
    }

    /// <summary>Gets what a filter is about: broadcaster, length, edition or genre.</summary>
    /// <param name="name">Name of the filter.</param>
    /// <returns>The group.</returns>
    public static string GroupOf(string name)
        => name.StartsWith("Sender: ", StringComparison.Ordinal) ? "Sender" : name.StartsWith("Länge: ", StringComparison.Ordinal) ? "Länge" : name.StartsWith("Mit ", StringComparison.Ordinal) ? "Mit" : "Genre";

    [GeneratedRegex(@"tagesschau|tagesthemen|\bheute\b|heute journal|nachrichten|brennpunkt|\baktuell\b|abendschau|zib\b", RegexOptions.IgnoreCase)]
    private static partial Regex NewsRegex();

    [GeneratedRegex(@"krimi|tatort|polizeiruf|kommissar|\bsoko\b|\bmord", RegexOptions.IgnoreCase)]
    private static partial Regex CrimeRegex();

    [GeneratedRegex(@"doku|terra ?x|reportage|\b37 ?°|planet|universum|geschichte|wissen|expedition|natur", RegexOptions.IgnoreCase)]
    private static partial Regex DocuRegex();

    [GeneratedRegex(@"sport|fußball|bundesliga|olympi|biathlon|skispringen|handball|tennis", RegexOptions.IgnoreCase)]
    private static partial Regex SportRegex();

    [GeneratedRegex(@"konzert|concert|musik|\boper\b|festival|sinfonie", RegexOptions.IgnoreCase)]
    private static partial Regex MusicRegex();

    [GeneratedRegex(@"spielfilm|fernsehfilm|\bfilme?\b|kino|komödie", RegexOptions.IgnoreCase)]
    private static partial Regex FilmRegex();
}
