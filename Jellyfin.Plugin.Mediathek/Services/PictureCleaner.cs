using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Jellyfin.Plugin.Mediathek.Services;

/// <summary>What was found in the picture.</summary>
public class PictureReport
{
    /// <summary>Gets or sets the picture area without black bars: left, top, right, bottom.</summary>
    public int[] Picture { get; set; } = [];

    /// <summary>Gets or sets a value indicating whether there are bars worth cutting.</summary>
    public bool HasBars { get; set; }

    /// <summary>Gets or sets the logo.</summary>
    public LogoMap? Logo { get; set; }

    /// <summary>Gets or sets the station the logo belongs to, or null when it is unknown.</summary>
    public string? Station { get; set; }

    /// <summary>Gets or sets the similarity to the known logo, 0 to 1.</summary>
    public double Similarity { get; set; }
}

/// <summary>How a logo was mixed into the picture: seen = Keep * original + Add, for every pixel and plane.</summary>
public class LogoMap
{
    /// <summary>Gets or sets the left edge in the full frame (even).</summary>
    public int X { get; set; }

    /// <summary>Gets or sets the top edge in the full frame (even).</summary>
    public int Y { get; set; }

    /// <summary>Gets or sets the width (even).</summary>
    public int W { get; set; }

    /// <summary>Gets or sets the height (even).</summary>
    public int H { get; set; }

    /// <summary>Gets the share of the original picture that is left, per plane.</summary>
    internal float[][] Keep { get; } = new float[3][];

    /// <summary>Gets the logo's own part, in 8-bit code values, per plane.</summary>
    internal float[][] Add { get; } = new float[3][];

    /// <summary>Gets the pixels that have to be filled from their surroundings, per plane.</summary>
    internal bool[][] Lost { get; } = new bool[3][];

    /// <summary>Gets the average picture beside the logo, for which the measurement is exact.</summary>
    internal float[][] Usual { get; } = new float[3][];

    /// <summary>Gets or sets the area the logo lies in.</summary>
    internal bool[] Zone { get; set; } = [];

    /// <summary>Gets the typical share of the picture that is still visible through the logo.</summary>
    public double Visible { get; internal set; }
}

/// <summary>Removes a station logo by reversing its transparency, and black bars. Needs nothing but ffmpeg.</summary>
/// <remarks>Order matters: bars are measured where logos never are (the middle of each side), the logo is then measured
/// only inside the real picture, and it is removed before the bars are cut.</remarks>
public class PictureCleaner
{
    private const float MinKeep = 0.22f;
    private const float MaxSlope = 0.2f;
    private readonly string _ffmpeg;
    private readonly string _ffprobe;

    /// <summary>Initializes a new instance of the <see cref="PictureCleaner"/> class.</summary>
    /// <param name="ffmpeg">Path of ffmpeg.</param>
    /// <param name="ffprobe">Path of ffprobe.</param>
    public PictureCleaner(string ffmpeg, string ffprobe)
    {
        _ffmpeg = ffmpeg;
        _ffprobe = ffprobe;
    }

    /// <summary>Looks for bars and a logo.</summary>
    /// <param name="file">Video file.</param>
    /// <param name="progress">Receives 0 to 1.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The findings.</returns>
    public async Task<PictureReport> AnalyseAsync(string file, Action<double>? progress, CancellationToken ct)
    {
        var info = await ProbeAsync(file, ct).ConfigureAwait(false);
        int w = info.Width, h = info.Height, wanted = w > 2000 ? 200 : 480;
        int cw = (int)(w * .27) & ~1, ch = (int)(h * .25) & ~1;
        var corners = new[] { new List<byte[]>(), new List<byte[]>() };
        var rows = new List<float[]>();
        var columns = new List<float[]>();
        var step = Math.Max(0.4, info.Duration / wanted);
        var filter = string.Create(CultureInfo.InvariantCulture, $"select='isnan(prev_selected_t)+gte(t-prev_selected_t,{step:0.###})'");
        using (var decoder = Start(["-skip_frame", "nokey", "-i", file, "-map", "0:v:0", "-vf", filter, "-fps_mode", "passthrough", "-pix_fmt", "yuv420p", "-f", "rawvideo", "pipe:1"], false, true, ct))
        {
            var frame = new byte[w * h * 3 / 2];
            while (await FillAsync(decoder.Process.StandardOutput.BaseStream, frame, ct).ConfigureAwait(false))
            {
                rows.Add(Profile(frame, w, h, true));
                columns.Add(Profile(frame, w, h, false));
                corners[0].Add(Cut(frame, w, h, 0, 0, cw, ch));
                corners[1].Add(Cut(frame, w, h, w - cw, 0, cw, ch));
                progress?.Invoke(Math.Min(1, rows.Count / (double)wanted) * .9);
            }

            await decoder.FinishAsync(ct).ConfigureAwait(false);
        }

        if (rows.Count < 8)
        {
            throw new InvalidOperationException("Das Video hat zu wenige auswertbare Bilder.");
        }

        var (top, bottom) = Span(rows, h);
        var (left, right) = Span(columns, w);
        left += left & 1;
        top += top & 1;
        right -= right & 1;
        bottom -= bottom & 1;
        var report = new PictureReport { Picture = [left, top, right, bottom], HasBars = (w - right + left) >= w * .012 || (h - bottom + top) >= h * .012 };

        // A logo cannot be told from a still picture when hardly anything changes.
        if (rows.Count >= 30)
        {
            var found = new[] { 0, 1 }.Select(i => FindLogo(corners[i], i == 0 ? 0 : w - cw, cw, ch, h, report.Picture)).OfType<(double Score, LogoMap Map)>().OrderByDescending(f => f.Score).ToList();
            if (found.Count > 0)
            {
                report.Logo = found[0].Map;
                (report.Station, report.Similarity) = StationLogos.Recognise(report.Logo, w, report.Picture);
            }
        }

        progress?.Invoke(1);
        return report;
    }

    /// <summary>Writes a cleaned copy.</summary>
    /// <param name="file">Source.</param>
    /// <param name="target">Target; its container is <paramref name="format"/>.</param>
    /// <param name="format">ffmpeg muxer name.</param>
    /// <param name="logo">Logo to remove, or null.</param>
    /// <param name="picture">Area to keep, or null for everything.</param>
    /// <param name="nvenc">Whether to encode on an NVIDIA card.</param>
    /// <param name="progress">Receives 0 to 1.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The share of frames the logo was removed from.</returns>
    public async Task<double> CleanAsync(string file, string target, string format, LogoMap? logo, int[]? picture, bool nvenc, Action<double>? progress, CancellationToken ct)
    {
        var info = await ProbeAsync(file, ct).ConfigureAwait(false);
        int w = info.Width, h = info.Height, bytes = info.Deep ? 2 : 1;
        var area = picture ?? [0, 0, w, h];
        int aw = area[2] - area[0], ah = area[3] - area[1];
        var pixels = info.Deep ? "yuv420p10le" : "yuv420p";

        // Both readers count frames the same way, so that every patch meets its own frame.
        var same = string.Create(CultureInfo.InvariantCulture, $"fps={info.Rate},setpts=N/({info.Rate})/TB,format={pixels}");
        var finish = string.Create(CultureInfo.InvariantCulture, $"crop={aw}:{ah}:{area[0]}:{area[1]},setpts=PTS+{info.VideoDelay:0.######}/TB");

        // Without its own colour details the patch would be converted, and show as a rectangle.
        var tags = string.Join(':', info.Colour.Select(c => c.Name switch { "-color_range" => "range", "-colorspace" => "colorspace", "-color_trc" => "color_trc", _ => "color_primaries" } + "=" + c.Value));
        tags = tags.Length == 0 ? string.Empty : ",setparams=" + tags;
        var encode = new List<string> { "-y", "-i", file };
        if (logo is null)
        {
            encode.AddRange(["-filter_complex", $"[0:v:0]{same},{finish}[v]"]);
        }
        else
        {
            encode.AddRange(["-f", "rawvideo", "-pix_fmt", pixels, "-s", $"{logo.W}x{logo.H}", "-framerate", info.Rate, "-i", "pipe:0"]);
            encode.AddRange(["-filter_complex", $"[0:v:0]{same}{tags}[full];[1:v]setpts=N/({info.Rate})/TB{tags}[patch];[full][patch]overlay={logo.X}:{logo.Y}:format={(info.Deep ? "yuv420p10" : "yuv420")}:eof_action=pass,{finish}[v]"]);
        }

        encode.AddRange(["-map", "[v]", "-map", "0:a?", "-map_metadata", "0", "-c:a", "copy", "-fps_mode", "passthrough"]);
        encode.AddRange(Encoder(info, nvenc, aw * (long)ah));
        foreach (var (name, value) in info.Colour)
        {
            encode.AddRange([name, value]);
        }

        if (format == "mp4")
        {
            encode.AddRange(["-movflags", "+faststart"]);
        }

        encode.AddRange(["-progress", "pipe:1", "-f", format, target]);
        var total = Math.Max(1, info.Duration * info.Fps);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var encoder = Start([.. encode], logo is not null, true, stop.Token);
        var watching = WatchAsync(encoder.Process.StandardOutput, total, progress);
        long count = 0;
        var share = 0d;
        if (logo is not null)
        {
            // Several frames are worked on at the same time; one remover each, as they keep scratch data.
            var workers = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);
            var removers = Enumerable.Range(0, workers).Select(_ => new LogoRemover(logo, info.Deep, true)).ToArray();
            using var decoder = Start(["-i", file, "-filter_complex", $"[0:v:0]{same},crop={logo.W}:{logo.H}:{logo.X}:{logo.Y}[v]", "-map", "[v]", "-fps_mode", "passthrough", "-pix_fmt", pixels, "-f", "rawvideo", "pipe:1"], false, true, stop.Token);
            var input = encoder.Process.StandardInput.BaseStream;
            var output = decoder.Process.StandardOutput.BaseStream;
            var size = logo.W * logo.H * 3 / 2 * bytes;
            var (now, later) = (Batch(), Batch());
            byte[][] Batch() => Enumerable.Range(0, workers).Select(_ => new byte[size]).ToArray();
            async Task<int> ReadAsync(byte[][] batch)
            {
                var n = 0;
                while (n < workers && await FillAsync(output, batch[n], stop.Token).ConfigureAwait(false))
                {
                    n++;
                }

                return n;
            }

            try
            {
                var have = await ReadAsync(now).ConfigureAwait(false);
                while (have > 0)
                {
                    var reading = ReadAsync(later);
                    var batch = now;
                    Parallel.For(0, have, i => removers[i].Apply(batch[i], logo.W, logo.H));
                    foreach (var other in removers)
                    {
                        other.Follow(removers[have - 1]);
                    }

                    for (var i = 0; i < have; i++)
                    {
                        await input.WriteAsync(batch[i], stop.Token).ConfigureAwait(false);
                    }

                    count += have;
                    have = await reading.ConfigureAwait(false);
                    (now, later) = (later, now);
                }

                input.Close();
            }
            catch (IOException) when (!ct.IsCancellationRequested)
            {
                // The encoder closed its input; its own message below says why.
                await encoder.FinishAsync(ct).ConfigureAwait(false);
                throw;
            }
            catch
            {
                await stop.CancelAsync().ConfigureAwait(false);
                throw;
            }

            await decoder.FinishAsync(ct).ConfigureAwait(false);
            share = removers.Sum(x => x.Removed) / (double)Math.Max(1, count);
        }

        var written = await watching.ConfigureAwait(false);
        await encoder.FinishAsync(ct).ConfigureAwait(false);
        if (written < total * .98 || (logo is not null && Math.Abs(count - written) > 1))
        {
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Nur {written} von {total:0} Bildern verarbeitet."));
        }

        return share;
    }

    /// <summary>Follows ffmpeg's progress and returns the number of frames written.</summary>
    private static async Task<long> WatchAsync(StreamReader lines, double total, Action<double>? progress)
    {
        long frames = 0;
        while (await lines.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (line.StartsWith("frame=", StringComparison.Ordinal) && long.TryParse(line.AsSpan(6), CultureInfo.InvariantCulture, out var n))
            {
                frames = n;
                progress?.Invoke(Math.Min(.999, n / total));
            }
        }

        return frames;
    }

    private static List<string> Encoder(VideoInfo info, bool nvenc, long area)
    {
        // Enough headroom for a second generation, but never many times the source.
        var limit = (long)Math.Max(area * (info.Deep ? 1.4 : 3.0), info.Bitrate * 1.7);
        var rate = new[] { "-maxrate", limit.ToString(CultureInfo.InvariantCulture), "-bufsize", (limit * 2).ToString(CultureInfo.InvariantCulture) };
        string[] codec = (info.Deep, nvenc) switch
        {
            (true, true) => ["-pix_fmt", "p010le", "-c:v", "hevc_nvenc", "-profile:v", "main10", "-preset", "p5", "-tune", "hq", "-rc", "vbr", "-cq", "24", "-b:v", "0", "-spatial-aq", "1", "-tag:v", "hvc1"],
            (true, false) => ["-c:v", "libx265", "-preset", "fast", "-crf", "19", "-tag:v", "hvc1"],
            (false, true) => ["-c:v", "h264_nvenc", "-profile:v", "high", "-preset", "p5", "-tune", "hq", "-rc", "vbr", "-cq", "20", "-b:v", "0", "-spatial-aq", "1", "-bf", "2"],
            _ => ["-c:v", "libx264", "-preset", "medium", "-crf", "18"]
        };
        return [.. codec, .. rate];
    }

    /// <summary>Brightness of every row (or column), read only from the middle 40 percent, where no logo can be.</summary>
    private static float[] Profile(byte[] frame, int w, int h, bool byRow)
    {
        int lines = byRow ? h : w, length = byRow ? w : h, from = length * 3 / 10, to = length * 7 / 10;
        var profile = new float[lines];
        var values = new byte[(to - from + 5) / 6];
        for (var i = 0; i < lines; i++)
        {
            for (int j = from, n = 0; j < to; j += 6)
            {
                values[n++] = byRow ? frame[(i * w) + j] : frame[(j * w) + i];
            }

            Array.Sort(values);
            profile[i] = values[values.Length * 4 / 5];
        }

        return profile;
    }

    private static (int From, int To) Span(List<float[]> profiles, int lines)
    {
        var need = Math.Max(2, profiles.Count / 100);
        var lit = Enumerable.Range(0, lines).Where(i => profiles.Count(p => p[i] > 22) >= need).ToArray();
        if (lit.Length < lines * .3)
        {
            return (0, lines);
        }

        int a = lit[0], b = lit[^1] + 1;
        var mean = Enumerable.Range(0, lines).Select(i => profiles.Average(p => p[i]) - 16).ToArray();
        for (var n = 0; n < 6 && a > 0 && mean[a] < .7f * mean[a + 4]; n++)
        {
            a++; // half-dark lines between bar and picture
        }

        for (var n = 0; n < 6 && b < lines && mean[b - 1] < .7f * mean[b - 5]; n++)
        {
            b--;
        }

        return (a, b);
    }

    private static byte[] Cut(byte[] frame, int w, int h, int x, int y, int cw, int ch)
    {
        var cut = new byte[cw * ch * 3 / 2];
        for (int plane = 0, offset = 0, at = 0; plane < 3; plane++)
        {
            var s = plane == 0 ? 1 : 2;
            for (var r = 0; r < ch / s; r++, at += cw / s)
            {
                Buffer.BlockCopy(frame, offset + (((y / s) + r) * (w / s)) + (x / s), cut, at, cw / s);
            }

            offset += w / s * (h / s);
        }

        return cut;
    }

    /// <summary>Strength of edges that are there in at least three quarters of all pictures.</summary>
    private static float[] StillEdges(List<byte[]> frames, int offset, int w, int h)
    {
        var strength = new float[w * h];
        var n = frames.Count;
        Parallel.For(1, h - 1, () => new short[n], (y, _, v) =>
        {
            for (var x = 1; x < w - 1; x++)
            {
                double sum = 0;
                foreach (var d in new[] { 1, w })
                {
                    var p = offset + (y * w) + x;
                    for (var i = 0; i < n; i++)
                    {
                        v[i] = (short)(frames[i][p + d] - frames[i][p - d]);
                    }

                    Array.Sort(v);
                    int low = v[n / 4], high = v[n * 3 / 4];
                    var still = low > 0 ? low : high < 0 ? -high : 0;
                    sum += still * still;
                }

                strength[(y * w) + x] = (float)Math.Sqrt(sum);
            }

            return v;
        }, _ => { });
        return strength;
    }

    private static (double Score, LogoMap Map)? FindLogo(List<byte[]> frames, int left, int cw, int ch, int height, int[] pic)
    {
        // Static edges, in brightness and colour, that belong neither to a bar nor to its border.
        var edges = StillEdges(frames, 0, cw, ch);
        for (var plane = 0; plane < 2; plane++)
        {
            var colour = StillEdges(frames, (cw * ch) + (plane * cw * ch / 4), cw / 2, ch / 2);
            for (var i = 0; i < edges.Length; i++)
            {
                edges[i] = Math.Max(edges[i], colour[(i / cw / 2 * (cw / 2)) + (i % cw / 2)]);
            }
        }

        var hit = new bool[edges.Length];
        for (var i = 0; i < edges.Length; i++)
        {
            int x = left + (i % cw), y = i / cw;
            hit[i] = edges[i] > 3 && x >= pic[0] + 3 && x < pic[2] - 3 && y >= pic[1] + 3;
        }

        hit = Vote(hit, cw, ch, 3);
        if (Largest(hit, edges, cw, ch, Math.Max(6, height / 60)) is not { } box || box.Count < 60)
        {
            return null;
        }

        // Stations keep a safe distance to the frame; dirt and vignettes do not.
        if (box.Y0 < height / 100 || left + box.X0 < height / 60 || (left > 0 && box.X1 > cw - (height / 60)))
        {
            return null;
        }

        var pad = Math.Max(12, height / 54);
        int x0 = Math.Max(Math.Max(pic[0] - left, 0), box.X0 - pad) & ~1, y0 = Math.Max(pic[1], box.Y0 - pad) & ~1;
        int x1 = Math.Min(Math.Min(pic[2] - left, cw), box.X1 + pad + 1) & ~1, y1 = Math.Min(ch, box.Y1 + pad + 1) & ~1;
        int w = x1 - x0, h = y1 - y0;
        if (w < 16 || h < 12 || w > cw * .95 || h > ch * .95)
        {
            return null;
        }

        var zone = new bool[w * h];
        for (var i = 0; i < zone.Length; i++)
        {
            int x = x0 + (i % w), y = y0 + (i / w);
            zone[i] = x >= box.X0 - 6 && x < box.X1 + 6 && y >= box.Y0 - 4 && y < box.Y1 + 4;
        }

        var map = new LogoMap { X = left + x0, Y = y0, W = w, H = h, Zone = zone };
        var half = new bool[w * h / 4];
        for (var i = 0; i < zone.Length; i++)
        {
            half[(i / w / 2 * (w / 2)) + (i % w / 2)] |= zone[i];
        }

        // How much the picture varies behind the logo, compared with right beside it, is what the logo lets through.
        var (mean, spread) = Statistics(frames, 0, cw, x0, y0, w, h);
        var fill = new Filler(zone, w, h);
        float[] meanBeside = fill.Filled(mean), spreadBeside = fill.Filled(spread);
        if (spreadBeside.Average() < 6)
        {
            return null;
        }

        var keep = new float[w * h];
        for (var i = 0; i < keep.Length; i++)
        {
            keep[i] = zone[i] ? Math.Clamp(spread[i] / (spreadBeside[i] + .001f), 0, 1) : 1;
        }

        var logo = new bool[w * h];
        for (var i = 0; i < logo.Length; i++)
        {
            logo[i] = zone[i] && (keep[i] < .92f || Math.Abs(mean[i] - meanBeside[i]) > 3.5f);
        }

        logo = Vote(logo, w, h, 4);
        var inside = Enumerable.Range(0, logo.Length).Where(i => logo[i]).Select(i => keep[i]).Order().ToArray();
        if (inside.Length < 80 || inside[inside.Length / 2] > .9f)
        {
            return null; // still scenery, not something laid over the picture
        }

        map.Visible = inside[inside.Length / 2];
        for (var i = 0; i < keep.Length; i++)
        {
            keep[i] = logo[i] ? keep[i] : 1;
        }

        var add = new float[w * h];
        for (var i = 0; i < keep.Length; i++)
        {
            add[i] = logo[i] ? mean[i] - (keep[i] * meanBeside[i]) : 0;
        }

        Refine(keep, add, mean, meanBeside, logo, w, h);
        var lost = new bool[w * h];
        for (var i = 0; i < keep.Length; i++)
        {
            int x = i % w, y = i / w;
            var slope = Math.Max(
                Math.Abs(keep[Math.Min(i + 1, (y * w) + w - 1)] - keep[Math.Max(i - 1, y * w)]),
                Math.Abs(keep[(Math.Min(y + 1, h - 1) * w) + x] - keep[(Math.Max(y - 1, 0) * w) + x]));

            // Too little picture left, or an outline where compression has mixed logo and picture.
            lost[i] = logo[i] && (keep[i] < MinKeep || slope > MaxSlope);
        }

        Close(lost, w, h);
        (map.Keep[0], map.Add[0], map.Lost[0], map.Usual[0]) = (keep, add, lost, meanBeside);
        var small = new Filler(half, w / 2, h / 2);
        for (var plane = 1; plane < 3; plane++)
        {
            var (m, _) = Statistics(frames, (cw * ch) + ((plane - 1) * cw * ch / 4), cw / 2, x0 / 2, y0 / 2, w / 2, h / 2);
            var beside = small.Filled(m);
            var (k, a, l, inLogo) = (new float[m.Length], new float[m.Length], new bool[m.Length], new bool[m.Length]);
            for (var i = 0; i < m.Length; i++)
            {
                // Colour has half the resolution, so each value has seen the average of four logo pixels.
                var p = (i / (w / 2) * 2 * w) + (i % (w / 2) * 2);
                k[i] = (keep[p] + keep[p + 1] + keep[p + w] + keep[p + w + 1]) / 4;
                inLogo[i] = k[i] < .995f;
                a[i] = inLogo[i] ? m[i] - (k[i] * beside[i]) : 0;
                var gone = new[] { p, p + 1, p + w, p + w + 1 }.Count(j => lost[j]);
                l[i] = k[i] < MinKeep || gone >= (map.Visible < MinKeep ? 1 : 2);
            }

            Smooth(a, k, inLogo, w / 2, h / 2);
            Close(l, w / 2, h / 2);
            (map.Keep[plane], map.Add[plane], map.Lost[plane], map.Usual[plane]) = (k, a, l, beside);
        }

        return (box.Sum, map);
    }

    /// <summary>Uses that a logo has one colour per area: this ties what it hides to what it adds, and the average
    /// brightness then tells its transparency far more precisely than the variation alone.</summary>
    private static void Refine(float[] keep, float[] add, float[] mean, float[] beside, bool[] logo, int w, int h)
    {
        for (var round = 0; round < 3; round++)
        {
            Even(keep, logo, w, h);
            for (var i = 0; i < keep.Length; i++)
            {
                add[i] = logo[i] ? mean[i] - (keep[i] * beside[i]) : 0;
            }

            Smooth(add, keep, logo, w, h);
            for (var i = 0; i < keep.Length; i++)
            {
                if (!logo[i] || keep[i] > .97f)
                {
                    continue;
                }

                var colour = add[i] / (1 - keep[i]);
                var contrast = colour - beside[i];
                if (Math.Abs(contrast) < 12)
                {
                    continue;
                }

                // Both answers, weighted by how uncertain each one is.
                float byMean = Math.Clamp((colour - mean[i]) / contrast, 0, 1), error = 3 / Math.Abs(contrast), trust = .0016f / (.0016f + (error * error));
                keep[i] += trust * (byMean - keep[i]);
                add[i] = colour * (1 - keep[i]);
            }
        }
    }

    /// <summary>Averages similar neighbours, so that areas get even while outlines stay.</summary>
    private static void Even(float[] keep, bool[] logo, int w, int h)
    {
        var old = (float[])keep.Clone();
        for (var i = 0; i < keep.Length; i++)
        {
            if (!logo[i])
            {
                continue;
            }

            int x = i % w, y = i / w;
            float sum = 0, weight = 0;
            for (var yy = Math.Max(0, y - 2); yy <= Math.Min(h - 1, y + 2); yy++)
            {
                for (var xx = Math.Max(0, x - 2); xx <= Math.Min(w - 1, x + 2); xx++)
                {
                    var j = (yy * w) + xx;
                    if (logo[j])
                    {
                        var d = (old[j] - old[i]) / .07f;
                        var g = MathF.Exp(-d * d);
                        sum += g * old[j];
                        weight += g;
                    }
                }
            }

            keep[i] = sum / weight;
        }
    }

    /// <summary>Evens out the colour of the logo, add / (1 - keep), over a small neighbourhood.</summary>
    private static void Smooth(float[] add, float[] keep, bool[] logo, int w, int h)
    {
        var old = (float[])add.Clone();
        for (var i = 0; i < add.Length; i++)
        {
            if (!logo[i])
            {
                continue;
            }

            int x = i % w, y = i / w;
            float sum = 0, weight = 0, own = old[i] / Math.Max(.02f, 1 - keep[i]);
            for (var yy = Math.Max(0, y - 3); yy <= Math.Min(h - 1, y + 3); yy++)
            {
                for (var xx = Math.Max(0, x - 3); xx <= Math.Min(w - 1, x + 3); xx++)
                {
                    var j = (yy * w) + xx;
                    var hides = 1 - keep[j];
                    if (!logo[j] || hides < .05f)
                    {
                        continue;
                    }

                    // Differently coloured parts stay apart; where little is hidden the colour is uncertain.
                    var d = ((old[j] / hides) - own) * Math.Min(hides, 1 - keep[i]) / 12;
                    var g = hides * hides * MathF.Exp(-d * d);
                    sum += g * old[j] / hides;
                    weight += g;
                }
            }

            if (weight > 0)
            {
                add[i] = sum / weight * (1 - keep[i]);
            }
        }
    }

    /// <summary>Adds small islands to the lost pixels: one stray pixel would shine into everything filled around it.</summary>
    private static void Close(bool[] lost, int w, int h)
    {
        var seen = new bool[lost.Length];
        var limit = Math.Max(12, lost.Length / 500);
        for (var start = 0; start < lost.Length; start++)
        {
            if (lost[start] || seen[start])
            {
                continue;
            }

            var island = new List<int> { start };
            seen[start] = true;
            for (var n = 0; n < island.Count; n++)
            {
                int x = island[n] % w, y = island[n] / w;
                foreach (var (xx, yy) in new[] { (x - 1, y), (x + 1, y), (x, y - 1), (x, y + 1) })
                {
                    if (xx >= 0 && yy >= 0 && xx < w && yy < h && !lost[(yy * w) + xx] && !seen[(yy * w) + xx])
                    {
                        seen[(yy * w) + xx] = true;
                        island.Add((yy * w) + xx);
                    }
                }
            }

            if (island.Count < limit)
            {
                island.ForEach(i => lost[i] = true);
            }
        }
    }

    private static (float[] Mean, float[] Spread) Statistics(List<byte[]> frames, int offset, int stride, int x0, int y0, int w, int h)
    {
        var (mean, spread) = (new float[w * h], new float[w * h]);
        for (var i = 0; i < mean.Length; i++)
        {
            var p = offset + ((y0 + (i / w)) * stride) + x0 + (i % w);
            long sum = 0, squares = 0;
            foreach (var f in frames)
            {
                int v = f[p];
                sum += v;
                squares += v * v;
            }

            var m = sum / (double)frames.Count;
            mean[i] = (float)m;
            spread[i] = (float)Math.Sqrt(Math.Max(0, (squares / (double)frames.Count) - (m * m)));
        }

        return (mean, spread);
    }

    private static bool[] Vote(bool[] a, int w, int h, int need)
    {
        var r = new bool[a.Length];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                // Beyond the border the outermost line is repeated: a logo may be cut there.
                var n = 0;
                for (var dy = -1; dy <= 1; dy++)
                {
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        n += a[(Math.Clamp(y + dy, 0, h - 1) * w) + Math.Clamp(x + dx, 0, w - 1)] ? 1 : 0;
                    }
                }

                r[(y * w) + x] = n >= need;
            }
        }

        return r;
    }

    /// <summary>The strongest group of edges; parts closer than <paramref name="gap"/> belong together.</summary>
    private static (int X0, int Y0, int X1, int Y1, double Sum, int Count)? Largest(bool[] hit, float[] weight, int w, int h, int gap)
    {
        var seen = new bool[hit.Length];
        (int X0, int Y0, int X1, int Y1, double Sum, int Count)? best = null;
        var stack = new Stack<int>();
        for (var start = 0; start < hit.Length; start++)
        {
            if (!hit[start] || seen[start])
            {
                continue;
            }

            (int X0, int Y0, int X1, int Y1, double Sum, int Count) g = (w, h, 0, 0, 0, 0);
            stack.Push(start);
            seen[start] = true;
            while (stack.TryPop(out var i))
            {
                int x = i % w, y = i / w;
                g = (Math.Min(g.X0, x), Math.Min(g.Y0, y), Math.Max(g.X1, x + 1), Math.Max(g.Y1, y + 1), g.Sum + weight[i], g.Count + 1);
                for (var yy = Math.Max(0, y - gap); yy <= Math.Min(h - 1, y + gap); yy++)
                {
                    for (var xx = Math.Max(0, x - gap); xx <= Math.Min(w - 1, x + gap); xx++)
                    {
                        var j = (yy * w) + xx;
                        if (hit[j] && !seen[j])
                        {
                            seen[j] = true;
                            stack.Push(j);
                        }
                    }
                }
            }

            if (best is null || g.Sum > best.Value.Sum)
            {
                best = g;
            }
        }

        return best;
    }

    private static async Task<bool> FillAsync(Stream stream, byte[] buffer, CancellationToken ct)
        => await stream.ReadAtLeastAsync(buffer, buffer.Length, false, ct).ConfigureAwait(false) == buffer.Length;

    private Tool Start(IEnumerable<string> args, bool writes, bool reads, CancellationToken ct)
        => new(_ffmpeg, ["-hide_banner", "-loglevel", "error", .. writes ? Array.Empty<string>() : ["-nostdin"], .. args], writes, reads, ct);

    private async Task<VideoInfo> ProbeAsync(string file, CancellationToken ct)
    {
        using var tool = new Tool(_ffprobe, ["-v", "error", "-select_streams", "v:0", "-show_streams", "-show_format", "-of", "json", file], false, true, ct);
        using var doc = await JsonDocument.ParseAsync(tool.Process.StandardOutput.BaseStream, default, ct).ConfigureAwait(false);
        await tool.FinishAsync(ct).ConfigureAwait(false);
        var v = doc.RootElement.GetProperty("streams")[0];
        var f = doc.RootElement.GetProperty("format");
        static string Text(JsonElement e, string name) => e.TryGetProperty(name, out var p) ? p.ToString() : string.Empty;
        static double Number(string s) => double.TryParse(s, CultureInfo.InvariantCulture, out var d) ? d : 0;
        var rate = Text(v, "avg_frame_rate");
        var parts = rate.Split('/');
        var fps = parts.Length == 2 && Number(parts[1]) > 0 ? Number(parts[0]) / Number(parts[1]) : 0;
        if (fps is < 5 or > 130)
        {
            (rate, fps) = ("25/1", 25);
        }

        var duration = Number(Text(v, "duration"));
        var colour = new[] { ("-color_range", "color_range"), ("-colorspace", "color_space"), ("-color_trc", "color_transfer"), ("-color_primaries", "color_primaries") }
            .Select(c => (c.Item1, Text(v, c.Item2))).Where(c => c.Item2.Length > 0 && c.Item2 is not ("unknown" or "reserved")).ToArray();
        return new VideoInfo(
            v.GetProperty("width").GetInt32() & ~1,
            v.GetProperty("height").GetInt32() & ~1,
            rate,
            fps,
            duration > 0 ? duration : Number(Text(f, "duration")),
            Text(v, "pix_fmt").Contains("10", StringComparison.Ordinal),
            Number(Text(v, "bit_rate")) is > 0 and var b ? b : Number(Text(f, "bit_rate")),
            Math.Max(0, Number(Text(v, "start_time")) - Number(Text(f, "start_time"))),
            colour);
    }

    private sealed record VideoInfo(int Width, int Height, string Rate, double Fps, double Duration, bool Deep, double Bitrate, double VideoDelay, (string Name, string Value)[] Colour);

    /// <summary>A child process that dies with its token and reports its own error text.</summary>
    private sealed class Tool : IDisposable
    {
        private readonly CancellationTokenRegistration _kill;
        private readonly Task<string> _errors;

        public Tool(string path, IEnumerable<string> args, bool writes, bool reads, CancellationToken ct)
        {
            var start = new ProcessStartInfo(path) { RedirectStandardInput = writes, RedirectStandardOutput = reads, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in args)
            {
                start.ArgumentList.Add(a);
            }

            Process = Process.Start(start) ?? throw new InvalidOperationException("ffmpeg startet nicht.");
            try
            {
                Process.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // finished already, or not allowed; both are fine
            }

            _errors = Process.StandardError.ReadToEndAsync(CancellationToken.None);
            _kill = ct.Register(Kill);
        }

        public Process Process { get; }

        public async Task FinishAsync(CancellationToken ct)
        {
            await Process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var text = (await _errors.ConfigureAwait(false)).Trim();
            if (Process.ExitCode != 0)
            {
                throw new InvalidOperationException("ffmpeg: " + text[..Math.Min(400, text.Length)]);
            }
        }

        public void Dispose()
        {
            _kill.Dispose();
            Kill();
            Process.Dispose();
        }

        private void Kill()
        {
            try
            {
                Process.Kill(true);
            }
            catch (InvalidOperationException)
            {
                // already finished
            }
        }
    }
}

/// <summary>Fills unknown pixels from the known ones around them, following lines that cross the gap.</summary>
internal sealed class Filler
{
    private const int Pairs = 8;
    private readonly int[] _targets;
    private readonly int[] _ends;
    private readonly float[] _share;
    private readonly float[] _near;
    private readonly bool _lines;
    private readonly int[] _inner;
    private readonly float[] _blurred;
    private readonly int _width;

    /// <summary>Initializes a new instance of the <see cref="Filler"/> class.</summary>
    /// <param name="unknown">The pixels to fill.</param>
    /// <param name="w">Width.</param>
    /// <param name="h">Height.</param>
    /// <param name="lines">Whether to prefer directions in which both ends look alike.</param>
    public Filler(bool[] unknown, int w, int h, bool lines = false)
    {
        _lines = lines;
        _width = w;
        _targets = Enumerable.Range(0, unknown.Length).Where(i => unknown[i]).ToArray();
        _ends = new int[_targets.Length * Pairs * 2];
        _share = new float[_targets.Length * Pairs];
        _near = new float[_targets.Length * Pairs];
        Parallel.For(0, _targets.Length, t =>
        {
            int x = _targets[t] % w, y = _targets[t] / w;
            for (var d = 0; d < Pairs; d++)
            {
                double dx = Math.Cos(d * Math.PI / Pairs), dy = Math.Sin(d * Math.PI / Pairs);
                var (a, ra) = Look(x, y, dx, dy);
                var (b, rb) = Look(x, y, -dx, -dy);
                var at = (t * Pairs) + d;
                if (a < 0 && b < 0)
                {
                    continue; // both weights stay 0
                }

                // With one end only, its value stands for both.
                _ends[at * 2] = a < 0 ? b : a;
                _ends[(at * 2) + 1] = b < 0 ? a : b;
                _share[at] = a < 0 || b < 0 ? .5f : (1f / (ra * ra)) / ((1f / (ra * ra)) + (1f / (rb * rb)));
                _near[at] = (a < 0 ? 0 : 1f / (ra * ra)) + (b < 0 ? 0 : 1f / (rb * rb));
            }
        });

        // Deep inside large areas the directions show as fine rays; those pixels are blurred afterwards.
        _inner = !lines ? [] : _targets.Where(i => i % w > 1 && i % w < w - 2 && i / w > 1 && i / w < h - 2
            && unknown[i - 2] && unknown[i + 2] && unknown[i - (2 * w)] && unknown[i + (2 * w)] && unknown[i - w - 1] && unknown[i - w + 1] && unknown[i + w - 1] && unknown[i + w + 1]).ToArray();
        _blurred = new float[_inner.Length];

        (int Index, int Distance) Look(int x, int y, double dx, double dy)
        {
            for (var r = 1; ; r++)
            {
                int xx = (int)Math.Round(x + (dx * r)), yy = (int)Math.Round(y + (dy * r));
                if (xx < 0 || yy < 0 || xx >= w || yy >= h)
                {
                    return (-1, 0);
                }

                if (!unknown[(yy * w) + xx])
                {
                    return ((yy * w) + xx, r);
                }
            }
        }
    }

    public void Fill(float[] a)
    {
        for (int t = 0, at = 0; t < _targets.Length; t++)
        {
            float sum = 0, weight = 0;
            for (var d = 0; d < Pairs; d++, at++)
            {
                float from = a[_ends[at * 2]], to = a[(_ends[(at * 2) + 1])], near = _near[at];
                if (_lines)
                {
                    var gap = (from - to) / 10;
                    near /= 1 + (gap * gap);
                }

                sum += near * (to + (_share[at] * (from - to)));
                weight += near;
            }

            if (weight > 0)
            {
                a[_targets[t]] = sum / weight;
            }
        }

        for (var round = 0; round < 4 && _inner.Length > 0; round++)
        {
            for (var n = 0; n < _inner.Length; n++)
            {
                var i = _inner[n];
                _blurred[n] = ((4 * a[i]) + (2 * (a[i - 1] + a[i + 1] + a[i - _width] + a[i + _width])) + a[i - _width - 1] + a[i - _width + 1] + a[i + _width - 1] + a[i + _width + 1]) / 16;
            }

            for (var n = 0; n < _inner.Length; n++)
            {
                a[_inner[n]] = _blurred[n];
            }
        }
    }

    public float[] Filled(float[] a)
    {
        var copy = (float[])a.Clone();
        Fill(copy);
        return copy;
    }
}

/// <summary>Takes a logo out of raw frames, and leaves frames alone that do not show it.</summary>
internal sealed class LogoRemover
{
    private const float Noise = 1.8f;
    private const float Bias = 2;
    private const float Power = 1.3f;
    private const int Reach = 4;
    private readonly LogoMap _map;
    private readonly bool _deep;
    private readonly int _x;
    private readonly int _y;
    private readonly Filler _beside;
    private readonly Filler[] _repair;
    private readonly float[][] _part;
    private readonly float[] _guess;
    private readonly bool[][] _logo = new bool[3][];
    private readonly Filler[] _around = new Filler[3];
    private readonly float[][] _smooth;
    private readonly double[][] _sums;
    private float _strength = 1;

    public LogoRemover(LogoMap map, bool deep, bool patch = false)
    {
        (_map, _deep) = (map, deep);
        (_x, _y) = patch ? (0, 0) : (map.X, map.Y);
        _beside = new Filler(map.Zone, map.W, map.H);
        _repair = [new(map.Lost[0], map.W, map.H, true), new(map.Lost[1], map.W / 2, map.H / 2, true), new(map.Lost[2], map.W / 2, map.H / 2, true)];
        _part = [new float[map.W * map.H], new float[map.W * map.H / 4], new float[map.W * map.H / 4]];
        _guess = new float[map.W * map.H];
        _smooth = [new float[_part[0].Length], new float[_part[1].Length], new float[_part[2].Length]];
        _sums = [new double[(map.W + 1) * (map.H + 1)], new double[(map.W + 1) * (map.H + 1)]];
        for (var plane = 0; plane < 3; plane++)
        {
            int w = plane == 0 ? map.W : map.W / 2, h = plane == 0 ? map.H : map.H / 2;
            var logo = _logo[plane] = new bool[w * h];
            for (var i = 0; i < logo.Length; i++)
            {
                logo[i] = map.Keep[plane][i] < .995f || map.Lost[plane][i];
            }

            _around[plane] = new Filler(logo, w, h, true);
        }
    }

    public long Removed { get; private set; }

    /// <summary>Takes over how strongly the logo showed last, for frames that do not tell.</summary>
    public void Follow(LogoRemover other) => _strength = other._strength;

    public void Apply(byte[] frame, int w, int h)
    {
        for (var plane = 0; plane < 3; plane++)
        {
            Move(frame, w, h, plane, false);
        }

        var k = _strength = Strength();
        if (k < .1f)
        {
            return;
        }

        Removed++;
        for (var plane = 0; plane < 3; plane++)
        {
            float[] a = _part[plane], keep = _map.Keep[plane], add = _map.Add[plane];
            for (var i = 0; i < a.Length; i++)
            {
                if (keep[i] < 1 || add[i] != 0)
                {
                    a[i] = Math.Clamp((a[i] - (k * add[i])) / Math.Max(.15f, 1 - (k * (1 - keep[i]))), 0, 255.75f);
                }
            }

            if (k > .9f)
            {
                Settle(plane);
            }

            _repair[plane].Fill(a);
            Move(frame, w, h, plane, true);
        }
    }

    /// <summary>Taking the logo out also magnifies compression noise. Where the result differs from its surroundings by no
    /// more than such noise, the surroundings are the better answer; real detail stays.</summary>
    private void Settle(int plane)
    {
        int w = plane == 0 ? _map.W : _map.W / 2, h = plane == 0 ? _map.H : _map.H / 2, row = w + 1;
        float[] a = _part[plane], calm = _smooth[plane], keep = _map.Keep[plane], usual = _map.Usual[plane];
        bool[] logo = _logo[plane], lost = _map.Lost[plane];
        Array.Copy(a, calm, a.Length);
        _around[plane].Fill(calm);
        double[] found = _sums[0], noise = _sums[1];
        for (int y = 0, i = 0; y < h; y++)
        {
            double f = 0, n = 0;
            for (var x = 0; x < w; x++, i++)
            {
                if (logo[i] && !lost[i])
                {
                    var d = a[i] - calm[i];
                    var e = (plane == 0 ? Noise : Noise * .6f) / Math.Max(.15f, keep[i]);

                    // An error in the transparency grows with the distance from the average brightness.
                    var far = .02f * (calm[i] - usual[i]) / Math.Max(.15f, keep[i]);
                    f += d * d;
                    n += (e * e) + (Bias * Bias) + (far * far);
                }

                var at = ((y + 1) * row) + x + 1;
                found[at] = found[at - row] + f;
                noise[at] = noise[at - row] + n;
            }
        }

        var reach = plane == 0 ? Reach : Math.Max(1, Reach / 2);
        for (int y = 0, i = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++, i++)
            {
                if (!logo[i] || lost[i])
                {
                    continue;
                }

                int x0 = Math.Max(0, x - reach), x1 = Math.Min(w, x + reach + 1), y0 = Math.Max(0, y - reach) * row, y1 = Math.Min(h, y + reach + 1) * row;
                double f = found[y1 + x1] - found[y0 + x1] - found[y1 + x0] + found[y0 + x0], n = noise[y1 + x1] - noise[y0 + x1] - noise[y1 + x0] + noise[y0 + x0];
                var real = (float)Math.Clamp(1 - (Power * n / Math.Max(f, 1e-3)), 0, 1);
                a[i] = calm[i] + (real * (a[i] - calm[i]));
            }
        }
    }

    /// <summary>How strongly the logo shows in this frame: 0 when absent, 1 when fully there, between while fading.</summary>
    private float Strength()
    {
        // Compare what is seen in the logo area with what the logo would do to a plain continuation of the surroundings.
        Array.Copy(_part[0], _guess, _guess.Length);
        _beside.Fill(_guess);
        double n = 0, sa = 0, sb = 0, saa = 0, sab = 0;
        for (var i = 0; i < _guess.Length; i++)
        {
            if (!_map.Zone[i])
            {
                continue;
            }

            double expected = _map.Add[0][i] - ((1 - _map.Keep[0][i]) * _guess[i]), seen = _part[0][i] - _guess[i];
            n++;
            sa += expected;
            sb += seen;
            saa += expected * expected;
            sab += expected * seen;
        }

        double variance = (saa / n) - (sa / n * sa / n), together = (sab / n) - (sa / n * sb / n);
        if (variance < 60)
        {
            return _strength; // a white logo on white says nothing; keep the last answer
        }

        var k = together / variance;
        return k > .72 ? 1 : k < .22 ? 0 : (float)k;
    }

    private void Move(byte[] frame, int w, int h, int plane, bool write)
    {
        int s = plane == 0 ? 1 : 2, stride = w / s, pw = _map.W / s, ph = _map.H / s;
        var start = (plane == 0 ? 0 : (w * h) + ((plane - 1) * w * h / 4)) + (_y / s * stride) + (_x / s);
        var a = _part[plane];
        for (int y = 0, i = 0; y < ph; y++)
        {
            for (int x = 0, p = start + (y * stride); x < pw; x++, p++, i++)
            {
                if (write)
                {
                    if (_deep)
                    {
                        var v = (int)((a[i] * 4) + .5f);
                        (frame[p * 2], frame[(p * 2) + 1]) = ((byte)v, (byte)(v >> 8));
                    }
                    else
                    {
                        frame[p] = (byte)Math.Min(255, a[i] + .5f);
                    }
                }
                else
                {
                    a[i] = _deep ? (frame[p * 2] | (frame[(p * 2) + 1] << 8)) / 4f : frame[p];
                }
            }
        }
    }
}
