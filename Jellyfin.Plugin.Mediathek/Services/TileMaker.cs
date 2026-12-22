using SkiaSharp;

namespace Jellyfin.Plugin.Mediathek.Services;

/// <summary>Draws the pictures of the channel's folders: a current still from the folder with its name on it.</summary>
public class TileMaker
{
    private const int Width = 960;
    private const int Height = 540;
    private static readonly (string Top, string Bottom)[] _colors =
    [
        ("#0f5c7a", "#072736"), ("#7a2f45", "#33101c"), ("#2f6b4f", "#0f2a1f"), ("#5a4691", "#211838"),
        ("#8a5a1f", "#38230a"), ("#2c5fa3", "#0e2444"), ("#76353a", "#2c1114"), ("#3b6f73", "#142b2d")
    ];

    private readonly SearchService _search;
    private readonly StreamResolver _resolver;
    private readonly IHttpClientFactory _http;

    /// <summary>Initializes a new instance of the <see cref="TileMaker"/> class.</summary>
    /// <param name="search">Search.</param>
    /// <param name="resolver">Stream resolver.</param>
    /// <param name="http">HTTP client factory.</param>
    public TileMaker(SearchService search, StreamResolver resolver, IHttpClientFactory http)
    {
        _search = search;
        _resolver = resolver;
        _http = http;
    }

    /// <summary>Draws a folder.</summary>
    /// <param name="shelf">The folder.</param>
    /// <param name="picture">The entry whose picture is used, or null to look for one.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A JPEG.</returns>
    public async Task<byte[]> DrawAsync(Shelf shelf, MediathekItem? picture, CancellationToken cancellationToken)
    {
        SKBitmap? still = null;

        // There are hundreds of folders below the letters; those get by without a still.
        if (picture is not null || (shelf.Request is not null && !shelf.Id.StartsWith("t:", StringComparison.Ordinal)))
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(12));
            try
            {
                still = await StillAsync(picture is null ? [.. (await _search.SearchAsync(shelf.Request!, limit.Token).ConfigureAwait(false)).Groups.Select(g => g.Main).Take(5)] : [picture], limit.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        using (still)
        {
            return Draw(shelf, still);
        }
    }

    /// <summary>Draws a programme without a picture.</summary>
    /// <param name="item">The entry.</param>
    /// <returns>A JPEG.</returns>
    public static byte[] Draw(MediathekItem item) => Draw(new Shelf(item.Channel, Titles.Plain(item.Title), null), null);

    private static byte[] Draw(Shelf shelf, SKBitmap? still)
    {
        using var surface = SKSurface.Create(new SKImageInfo(Width, Height));
        var canvas = surface.Canvas;
        var (top, bottom) = _colors[shelf.Id.Aggregate(0, (h, c) => ((h * 31) + c) & 0xffff) % _colors.Length];
        using (var paint = new SKPaint { Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(Width, Height), [SKColor.Parse(top), SKColor.Parse(bottom)], SKShaderTileMode.Clamp) })
        {
            canvas.DrawRect(0, 0, Width, Height, paint);
        }

        if (still is not null)
        {
            var scale = Math.Max(Width / (float)still.Width, Height / (float)still.Height);
            var target = SKRect.Create((Width - (still.Width * scale)) / 2, (Height - (still.Height * scale)) / 3, still.Width * scale, still.Height * scale);
            using var image = SKImage.FromBitmap(still);
            canvas.DrawImage(image, target, new SKSamplingOptions(SKCubicResampler.Mitchell));
            using var shade = new SKPaint { Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(0, Height), [new SKColor(0, 0, 0, 40), new SKColor(0, 0, 0, 215)], [.25f, 1], SKShaderTileMode.Clamp) };
            canvas.DrawRect(0, 0, Width, Height, shade);
        }

        using var face = SKTypeface.FromFamilyName("Noto Sans", SKFontStyle.Bold) ?? SKTypeface.Default;
        var big = shelf.Name.Length <= 3;
        using var font = new SKFont(face, big ? 200 : 76);
        using var text = new SKPaint { Color = SKColors.White, IsAntialias = true };
        var lines = Wrap(shelf.Name, font, Width - 100);
        while (lines.Count > 3 || lines.Exists(l => font.MeasureText(l) > Width - 100))
        {
            font.Size -= 6;
            lines = Wrap(shelf.Name, font, Width - 100);
            if (font.Size < 34)
            {
                break;
            }
        }

        var step = font.Size * 1.16f;
        var y = big ? (Height + (font.Size * .7f)) / 2 : Height - 52 - ((lines.Count - 1) * step);
        foreach (var line in lines)
        {
            canvas.DrawText(line, big ? (Width - font.MeasureText(line)) / 2 : 50, y, SKTextAlign.Left, font, text);
            y += step;
        }

        using var result = surface.Snapshot();
        using var data = result.Encode(SKEncodedImageFormat.Jpeg, 88);
        return data.ToArray();
    }

    private static List<string> Wrap(string text, SKFont font, float width)
    {
        var lines = new List<string>();
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (lines.Count > 0 && font.MeasureText(lines[^1] + " " + word) <= width)
            {
                lines[^1] += " " + word;
            }
            else
            {
                lines.Add(word);
            }
        }

        return lines;
    }

    private async Task<SKBitmap?> StillAsync(IReadOnlyList<MediathekItem> items, CancellationToken ct)
    {
        foreach (var item in items)
        {
            if (await _resolver.PictureAsync(item, ct).ConfigureAwait(false) is not { } url)
            {
                continue;
            }

            try
            {
                var bytes = await _http.CreateClient(MediaBrowser.Common.Net.NamedClient.Default).GetByteArrayAsync(new Uri(url), ct).ConfigureAwait(false);
                if (SKBitmap.Decode(bytes) is { Width: >= 400 } still)
                {
                    return still;
                }
            }
            catch (HttpRequestException)
            {
                // try the next one
            }
        }

        return null;
    }
}
