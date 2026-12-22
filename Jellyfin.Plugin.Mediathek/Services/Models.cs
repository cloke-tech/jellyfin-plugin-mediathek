using System.Text.Json.Serialization;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Mediathek.Services;

/// <summary>Which audio/video edition of a programme an entry stands for.</summary>
public enum Edition
{
    /// <summary>The normal broadcast version.</summary>
    Main,

    /// <summary>Audio description.</summary>
    AudioDescription,

    /// <summary>Sign language.</summary>
    SignLanguage,

    /// <summary>Original language.</summary>
    Original,

    /// <summary>Subtitles burnt into the picture.</summary>
    Subtitled,

    /// <summary>Speech raised over music and noise.</summary>
    ClearSpeech
}

/// <summary>One concrete stream or file.</summary>
public class StreamSource
{
    /// <summary>Gets or sets the stable key, e.g. 2160-hevc.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Gets or sets the display name.</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>Gets or sets the media URL.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Url { get; set; } = string.Empty;

    /// <summary>Gets or sets the container: mp4, webm or hls.</summary>
    public string Container { get; set; } = "mp4";

    /// <summary>Gets or sets the video codec.</summary>
    public string VideoCodec { get; set; } = "h264";

    /// <summary>Gets or sets the audio codec.</summary>
    public string AudioCodec { get; set; } = "aac";

    /// <summary>Gets or sets the audio language.</summary>
    public string Language { get; set; } = "deu";

    /// <summary>Gets or sets the width.</summary>
    public int Width { get; set; }

    /// <summary>Gets or sets the height.</summary>
    public int Height { get; set; }

    /// <summary>Gets or sets the total bitrate in bit/s.</summary>
    public int? Bitrate { get; set; }

    /// <summary>Gets or sets the frame rate.</summary>
    public float? FrameRate { get; set; }

    /// <summary>Gets or sets the size in bytes.</summary>
    public long? Size { get; set; }

    /// <summary>Gets or sets a value indicating whether the stream is HDR.</summary>
    public bool Hdr { get; set; }

    /// <summary>Gets or sets a reduced master playlist, needed when audio is a separate HLS rendition.</summary>
    public string? Playlist { get; set; }

    /// <summary>Gets or sets the streams found by ffprobe (4K only).</summary>
    public List<MediaStream>? Probed { get; set; }
}

/// <summary>An external subtitle.</summary>
public class SubtitleSource
{
    /// <summary>Gets or sets the WebVTT URL.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Gets or sets the language.</summary>
    public string Language { get; set; } = "deu";

    /// <summary>Gets or sets a value indicating whether the subtitle belongs to the picture (foreign dialogue).</summary>
    public bool Forced { get; set; }
}

/// <summary>A Mediathek entry.</summary>
public class MediathekItem
{
    /// <summary>Gets or sets the stable key.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Gets or sets the broadcaster.</summary>
    public string Channel { get; set; } = string.Empty;

    /// <summary>Gets or sets the topic or series.</summary>
    public string Topic { get; set; } = string.Empty;

    /// <summary>Gets or sets the title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the description.</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>Gets or sets the broadcast time (unix seconds).</summary>
    public long Timestamp { get; set; }

    /// <summary>Gets or sets the duration in seconds.</summary>
    public int Duration { get; set; }

    /// <summary>Gets or sets the web page.</summary>
    public string Website { get; set; } = string.Empty;

    /// <summary>Gets or sets the listed standard URL.</summary>
    public string UrlVideo { get; set; } = string.Empty;

    /// <summary>Gets or sets the listed low quality URL.</summary>
    public string UrlLow { get; set; } = string.Empty;

    /// <summary>Gets or sets the listed HD URL.</summary>
    public string UrlHd { get; set; } = string.Empty;

    /// <summary>Gets or sets the image URL, when known.</summary>
    public string? Image { get; set; }

    /// <summary>Gets or sets the time the streams were resolved.</summary>
    public DateTime? ResolvedAt { get; set; }

    /// <summary>Gets or sets the streams, best first.</summary>
    public List<StreamSource> Sources { get; set; } = [];

    /// <summary>Gets or sets the subtitles.</summary>
    public List<SubtitleSource> Subtitles { get; set; } = [];

    /// <summary>Gets or sets a value indicating whether the film list knows subtitles.</summary>
    public bool HasSubtitles { get; set; }

    /// <summary>Gets or sets the keys of the other editions of the same programme.</summary>
    public List<string> Versions { get; set; } = [];

    /// <summary>Gets or sets a value indicating whether only an old film list knows the entry.</summary>
    public bool Archived { get; set; }

    /// <summary>Gets or sets the folders in which Jellyfin knows the entry only with its listed address, because its streams had not been looked up.</summary>
    public string[] Rough { get; set; } = [];

    /// <summary>Gets the edition.</summary>
    [JsonIgnore]
    public Edition Edition => Titles.EditionOf(Title);
}

/// <summary>A folder found by a search.</summary>
/// <param name="Id">Folder id.</param>
/// <param name="Picture">Key of the entry whose picture it shows.</param>
/// <param name="Count">Programmes inside.</param>
public record FoundFolder(string Id, string Picture, int Count);

/// <summary>A programme with all its editions.</summary>
public class MediathekGroup
{
    /// <summary>Gets the editions, the normal one first.</summary>
    public List<MediathekItem> Items { get; } = [];

    /// <summary>Gets the edition that stands for the programme.</summary>
    public MediathekItem Main => Items[0];
}
