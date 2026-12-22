using System.Text.Json;

namespace Jellyfin.Plugin.Mediathek.Services;

/// <summary>A known station logo: how opaque it is, on a grid of 960 by 540 points.</summary>
public class StationLogo
{
    /// <summary>Gets or sets the station.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the left edge on the grid.</summary>
    public int X { get; set; }

    /// <summary>Gets or sets the top edge on the grid.</summary>
    public int Y { get; set; }

    /// <summary>Gets or sets the width on the grid.</summary>
    public int W { get; set; }

    /// <summary>Gets or sets the opacity of each point, 0 to 255.</summary>
    public byte[] Opacity { get; set; } = [];
}

/// <summary>Tells which station a logo belongs to by comparing shape and position.</summary>
/// <remarks>The broadcaster named by the film list is no help here: KiKA films, for one, may carry the logo of ZDFtivi.</remarks>
public static class StationLogos
{
    private const int GridWidth = 960;
    private static readonly Lazy<IReadOnlyList<StationLogo>> _known = new(Load);

    /// <summary>Finds the station.</summary>
    /// <param name="map">The measured logo.</param>
    /// <param name="frameWidth">Width of the video.</param>
    /// <param name="picture">Picture area; parts of a logo outside of it were not measured.</param>
    /// <returns>Name and similarity; the name is null when nothing fits.</returns>
    public static (string? Name, double Similarity) Recognise(LogoMap map, int frameWidth, int[] picture)
    {
        var seen = Sample(map, frameWidth, string.Empty);
        var scale = GridWidth / (double)frameWidth;
        int left = (int)Math.Ceiling(picture[0] * scale) + 2, right = (int)(picture[2] * scale) - 2;
        var best = (Name: (string?)null, Similarity: 0d);
        Search(false);
        if (best.Similarity < .72)
        {
            // In films with bars the logo often moves into the picture; then the shape alone has to fit.
            Search(true);
        }

        return best.Similarity >= .72 ? best : (null, best.Similarity);

        void Search(bool anywhere)
        {
            foreach (var logo in _known.Value)
            {
                int ox = anywhere ? seen.X - logo.X : 0, oy = anywhere ? seen.Y - logo.Y : 0;
                for (var dy = oy - 5; dy <= oy + 5; dy++)
                {
                    for (var dx = ox - 5; dx <= ox + 5; dx++)
                    {
                        var s = Compare(seen, logo, dx, dy, left, right);
                        if (s > best.Similarity)
                        {
                            best = (logo.Name, s);
                        }
                    }
                }
            }
        }
    }

    /// <summary>Puts a measured logo on the common grid.</summary>
    /// <param name="map">The measured logo.</param>
    /// <param name="frameWidth">Width of the video.</param>
    /// <param name="name">Station name.</param>
    /// <returns>The logo.</returns>
    public static StationLogo Sample(LogoMap map, int frameWidth, string name)
    {
        var scale = frameWidth / (double)GridWidth;
        int x0 = (int)(map.X / scale), y0 = (int)(map.Y / scale), w = (int)(map.W / scale), h = (int)(map.H / scale);
        var o = new byte[w * h];
        for (var i = 0; i < o.Length; i++)
        {
            double sum = 0;
            var n = 0;
            for (var y = (int)((y0 + (i / w)) * scale) - map.Y; y < Math.Max(((y0 + (i / w) + 1) * scale) - map.Y, 1); y++)
            {
                for (var x = (int)((x0 + (i % w)) * scale) - map.X; x < Math.Max(((x0 + (i % w) + 1) * scale) - map.X, 1); x++)
                {
                    if (x >= 0 && y >= 0 && x < map.W && y < map.H)
                    {
                        sum += 1 - map.Keep[0][(y * map.W) + x];
                        n++;
                    }
                }
            }

            o[i] = (byte)(n == 0 ? 0 : sum / n * 255);
        }

        return new StationLogo { Name = name, X = x0, Y = y0, W = w, Opacity = o };
    }

    private static double Compare(StationLogo a, StationLogo b, int dx, int dy, int left, int right)
    {
        int ah = a.Opacity.Length / a.W, bh = b.Opacity.Length / b.W;
        int x0 = Math.Max(left, Math.Min(a.X, b.X + dx)), x1 = Math.Min(right, Math.Max(a.X + a.W, b.X + dx + b.W));
        int y0 = Math.Min(a.Y, b.Y + dy), y1 = Math.Max(a.Y + ah, b.Y + dy + bh);
        if (x1 - x0 < 8 || Math.Abs(a.X - b.X) > 400)
        {
            return 0;
        }

        double n = 0, sa = 0, sb = 0, saa = 0, sbb = 0, sab = 0;
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                double p = At(a, ah, x, y), q = At(b, bh, x - dx, y - dy);
                n++;
                sa += p;
                sb += q;
                saa += p * p;
                sbb += q * q;
                sab += p * q;
            }
        }

        var d = ((n * saa) - (sa * sa)) * ((n * sbb) - (sb * sb));
        return d <= 0 ? 0 : ((n * sab) - (sa * sb)) / Math.Sqrt(d);
    }

    private static int At(StationLogo l, int h, int x, int y)
        => x < l.X || y < l.Y || x >= l.X + l.W || y >= l.Y + h ? 0 : l.Opacity[((y - l.Y) * l.W) + x - l.X];

    private static IReadOnlyList<StationLogo> Load()
    {
        using var s = typeof(StationLogos).Assembly.GetManifestResourceStream("Jellyfin.Plugin.Mediathek.Web.logos.json");
        return s is null ? [] : JsonSerializer.Deserialize<List<StationLogo>>(s) ?? [];
    }
}
