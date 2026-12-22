using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Mediathek.Services;

/// <summary>Reads HLS master playlists.</summary>
public static partial class HlsMaster
{
    /// <summary>Lists the video variants. Variants with separate audio get their own reduced master playlist,
    /// otherwise the result would be silent.</summary>
    /// <param name="text">Playlist text.</param>
    /// <param name="baseUri">Address the playlist was loaded from.</param>
    /// <returns>The variants.</returns>
    public static IEnumerable<StreamSource> Parse(string text, Uri baseUri)
    {
        var lines = text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < lines.Length; i++)
        {
            if (!lines[i].StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
            {
                continue;
            }

            var uriLine = lines.Skip(i + 1).FirstOrDefault(l => l[0] != '#');
            var attributes = Attributes(lines[i]);
            var codecs = attributes.GetValueOrDefault("CODECS", "avc1");
            var size = attributes.GetValueOrDefault("RESOLUTION", string.Empty).Split('x');
            if (uriLine is null || size.Length != 2
                || !int.TryParse(size[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var width)
                || !int.TryParse(size[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var height))
            {
                continue; // audio only or unusable
            }

            var uri = new Uri(baseUri, uriLine).ToString();
            string? playlist = null;
            if (attributes.TryGetValue("AUDIO", out var group))
            {
                var audio = lines.Where(l => l.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal))
                    .Select(Attributes)
                    .Where(a => a.GetValueOrDefault("TYPE") == "AUDIO" && a.GetValueOrDefault("GROUP-ID") == group && a.ContainsKey("URI"))
                    .OrderBy(a => a.GetValueOrDefault("DEFAULT") == "YES" ? 0 : 1)
                    .FirstOrDefault();
                if (audio is not null)
                {
                    playlist = "#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-INDEPENDENT-SEGMENTS\n"
                        + $"#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"a\",NAME=\"{audio.GetValueOrDefault("NAME", "Audio")}\",LANGUAGE=\"{audio.GetValueOrDefault("LANGUAGE", "de")}\",DEFAULT=YES,AUTOSELECT=YES,URI=\"{new Uri(baseUri, audio["URI"])}\"\n"
                        + $"#EXT-X-STREAM-INF:BANDWIDTH={attributes.GetValueOrDefault("BANDWIDTH", "1")},CODECS=\"{codecs}\",RESOLUTION={width}x{height},AUDIO=\"a\"\n{uri}\n";
                }
            }

            yield return new StreamSource
            {
                Url = uri,
                Container = "hls",
                VideoCodec = codecs.Contains("hvc1", StringComparison.Ordinal) || codecs.Contains("hev1", StringComparison.Ordinal) ? "hevc" : "h264",
                Width = width,
                Height = height,
                Hdr = attributes.GetValueOrDefault("VIDEO-RANGE", "SDR") != "SDR",
                Bitrate = int.TryParse(attributes.GetValueOrDefault("AVERAGE-BANDWIDTH", attributes.GetValueOrDefault("BANDWIDTH")), NumberStyles.Integer, CultureInfo.InvariantCulture, out var b) ? b : null,
                FrameRate = float.TryParse(attributes.GetValueOrDefault("FRAME-RATE"), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : null,
                Playlist = playlist
            };
        }
    }

    /// <summary>Lists the subtitle playlists.</summary>
    /// <param name="text">Playlist text.</param>
    /// <param name="baseUri">Address the playlist was loaded from.</param>
    /// <returns>The subtitle playlists.</returns>
    public static IEnumerable<(Uri Uri, string Language, bool Forced)> Subtitles(string text, Uri baseUri)
        => text.Split('\n', StringSplitOptions.TrimEntries)
            .Where(l => l.StartsWith("#EXT-X-MEDIA:TYPE=SUBTITLES", StringComparison.Ordinal))
            .Select(Attributes)
            .Where(a => a.ContainsKey("URI"))
            .Select(a => (new Uri(baseUri, a["URI"]), a.GetValueOrDefault("LANGUAGE", "de"), a.GetValueOrDefault("FORCED") == "YES"));

    private static Dictionary<string, string> Attributes(string line)
        => AttributeRegex().Matches(line[(line.IndexOf(':', StringComparison.Ordinal) + 1)..])
            .GroupBy(m => m.Groups[1].Value)
            .ToDictionary(g => g.Key, g => g.First().Groups[2].Value.Trim('"'), StringComparer.Ordinal);

    [GeneratedRegex("([A-Z0-9-]+)=(\"[^\"]*\"|[^,]*)")]
    private static partial Regex AttributeRegex();
}
