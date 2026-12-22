using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Mediathek.Services;

/// <summary>Reads editions out of titles and compares texts the way people type them.</summary>
public static partial class Titles
{
    private static readonly HashSet<string> _generic = new(StringComparer.Ordinal)
    {
        "folge", "teil", "staffel", "episode", "sendung", "ganze", "januar", "februar", "marz", "april", "juni", "juli", "august", "september",
        "oktober", "november", "dezember", "montag", "dienstag", "mittwoch", "donnerstag", "freitag", "samstag", "sonntag", "spielfilm", "fernsehfilm", "film"
    };

    /// <summary>Gets the edition a title stands for.</summary>
    /// <param name="title">The title.</param>
    /// <returns>The edition.</returns>
    public static Edition EditionOf(string title)
    {
        var tags = string.Join(' ', TagRegex().Matches(title).Select(m => m.Value));
        return tags.Length == 0 ? Edition.Main
            : AudioRegex().IsMatch(tags) ? Edition.AudioDescription
            : SignRegex().IsMatch(tags) ? Edition.SignLanguage
            : OriginalRegex().IsMatch(tags) ? Edition.Original
            : ClearRegex().IsMatch(tags) ? Edition.ClearSpeech
            : Edition.Subtitled;
    }

    /// <summary>Gets a title without its edition.</summary>
    /// <param name="title">The title.</param>
    /// <returns>The plain title.</returns>
    public static string Plain(string title)
    {
        var plain = SpaceRegex().Replace(TagRegex().Replace(title, " "), " ").Trim(' ', '-', '–', '|');
        return plain.Length > 0 ? plain : title;
    }

    /// <summary>Gets the name shown for an edition.</summary>
    /// <param name="item">The entry.</param>
    /// <returns>The name.</returns>
    public static string Name(MediathekItem item) => item.Edition switch
    {
        Edition.AudioDescription => "Audiodeskription",
        Edition.SignLanguage => "Gebärdensprache",
        Edition.Original when LanguageRegex().Match(item.Title) is { Success: true } language => language.Groups[1].Value,
        Edition.Original => WithSubtitlesRegex().IsMatch(item.Title) ? "Originalversion mit Untertiteln" : "Originalversion",
        Edition.Subtitled => "Mit Untertiteln",
        Edition.ClearSpeech => "Klare Sprache",
        _ => "Normal"
    };

    /// <summary>Reduces a text to lower case words without umlauts, accents and punctuation; "Münster", "Muenster" and "Munster" become equal.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The folded text.</returns>
    public static string Fold(string text)
    {
        var folded = new StringBuilder(text.Length);
        foreach (var c in text.ToLowerInvariant().Replace("ß", "ss", StringComparison.Ordinal).Normalize(NormalizationForm.FormD))
        {
            if (char.IsLetterOrDigit(c))
            {
                // ae, oe and ue are how umlauts are typed without the keys for them.
                if (c == 'e' && folded.Length > 0 && (folded[^1] is 'a' or 'o' or 'u'))
                {
                    continue;
                }

                folded.Append(c);
            }
            else if (char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark && folded.Length > 0 && folded[^1] != ' ')
            {
                folded.Append(' ');
            }
        }

        return folded.ToString().TrimEnd();
    }

    /// <summary>Gets a text that is equal for all editions of a programme.</summary>
    /// <param name="item">The entry.</param>
    /// <returns>The text.</returns>
    public static string KeyOf(MediathekItem item) => item.Channel + "|" + Fold(item.Topic) + "|" + Fold(Plain(item.Title));

    /// <summary>Puts the editions of a programme together, keeping the order of the first one found.</summary>
    /// <param name="items">The entries.</param>
    /// <returns>The programmes.</returns>
    public static List<MediathekGroup> Group(IEnumerable<MediathekItem> items)
    {
        var groups = new List<MediathekGroup>();
        var known = new Dictionary<string, List<MediathekGroup>>(StringComparer.Ordinal);
        var works = new Dictionary<string, List<MediathekGroup>>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var key = KeyOf(item);
            if (!known.TryGetValue(key, out var same))
            {
                known[key] = same = [];
            }

            var name = Name(item);
            var home = same
                .Where(g => Math.Abs(g.Main.Duration - item.Duration) <= Math.Max(90, item.Duration * .04))
                .Where(g => g.Items.TrueForAll(i => Name(i) != name || (i.Timestamp == item.Timestamp && i.Duration == item.Duration)))
                .Where(g => Math.Abs(g.Main.Timestamp - item.Timestamp) < 60L * 86400)
                .MinBy(g => Math.Abs(g.Main.Timestamp - item.Timestamp));
            // The same film or episode is often listed by several broadcasters, or again after a rerun.
            var work = WorkOf(item);
            if (home is null && work is not null && works.TryGetValue(work, out var others))
            {
                home = others.Find(g => Math.Abs(g.Main.Duration - item.Duration) <= Math.Max(90, item.Duration * .02));
            }

            if (home is null)
            {
                home = new MediathekGroup();
                same.Add(home);
                groups.Add(home);
                if (work is not null)
                {
                    if (!works.TryGetValue(work, out var list))
                    {
                        works[work] = list = [];
                    }

                    list.Add(home);
                }
            }
            else if (home.Items.Exists(i => Name(i) == name))
            {
                continue; // the same broadcast listed twice
            }

            home.Items.Add(item);
        }

        foreach (var group in groups.Where(g => g.Items.Count > 1))
        {
            group.Items.Sort((a, b) => Rank(a.Edition).CompareTo(Rank(b.Edition)));
        }

        return groups;
    }

    /// <summary>Gets a name by which a film or episode is recognised at any broadcaster, or null when its title is not telling enough.</summary>
    private static string? WorkOf(MediathekItem item)
    {
        if (item.Duration < 1200)
        {
            return null;
        }

        var title = Fold(NumberRegex().Replace(Plain(item.Title), " "));
        var topic = Fold(item.Topic);
        if (topic.Length > 0 && title.StartsWith(topic + " ", StringComparison.Ordinal))
        {
            title = title[(topic.Length + 1)..];
        }

        var words = title.Split(' ').Where(w => w.Length >= 4 && !w.All(char.IsDigit) && !_generic.Contains(w) && !topic.Contains(w, StringComparison.Ordinal)).Distinct().Count();

        // A single word like "Ronny" is only telling together with the series.
        return words >= 2 ? title : words == 1 && topic.Length > 0 ? title + "|" + topic.Split(' ')[0] : null;
    }

    private static int Rank(Edition e) => e switch { Edition.Main => 0, Edition.Subtitled => 1, Edition.ClearSpeech => 2, Edition.AudioDescription => 3, Edition.SignLanguage => 4, _ => 5 };

    [GeneratedRegex(@"[\(\[]\s*(?:mit\s+)?(?:audio-?deskription|ad|h(?:ö|oe)rfassung|(?:deutscher\s+|österreichischer\s+)?geb(?:ä|ae)rdensprache|dgs|ögs|untertiteln?|ut|omu|omeu|ov|original(?:version|fassung|ton)(?:\s+mit\s+(?:deutschen\s+)?untertiteln?)?|englisch|französisch|spanisch|italienisch|türkisch|dänisch|schwedisch|norwegisch|klare\s+sprache|für\s+h(?:ö|oe)rgesch(?:ä|ae)digte)\s*[\)\]]|\s[-–|]\s*(?:mit\s+)?(?:audiodeskription|h(?:ö|oe)rfassung|geb(?:ä|ae)rdensprache|untertiteln?|klare\s+sprache|originalversion|originalfassung)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"deskription|\bad\b|rfassung", RegexOptions.IgnoreCase)]
    private static partial Regex AudioRegex();

    [GeneratedRegex(@"rdensprache|\bdgs\b|\bögs\b", RegexOptions.IgnoreCase)]
    private static partial Regex SignRegex();

    [GeneratedRegex(@"original|\bov\b|\bomu\b|\bomeu\b|(?:italien|türk|dän|schwed|norweg|span|franz(?:ö|oe)s|engl)isch", RegexOptions.IgnoreCase)]
    private static partial Regex OriginalRegex();

    [GeneratedRegex(@"[\(\[]\s*(englisch|französisch|spanisch|italienisch|türkisch|dänisch|schwedisch|norwegisch)\s*[\)\]]", RegexOptions.IgnoreCase)]
    private static partial Regex LanguageRegex();

    [GeneratedRegex(@"klare", RegexOptions.IgnoreCase)]
    private static partial Regex ClearRegex();

    [GeneratedRegex(@"untertitel|\bomu\b|\bomeu\b", RegexOptions.IgnoreCase)]
    private static partial Regex WithSubtitlesRegex();

    [GeneratedRegex(@"\(\s*S?\d+\s*/\s*E?\d+\s*\)|\(\s*(?:19|20)\d\d\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex NumberRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpaceRegex();
}
