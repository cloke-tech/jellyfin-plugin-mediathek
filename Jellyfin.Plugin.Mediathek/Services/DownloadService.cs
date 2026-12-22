using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Threading.Channels;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediathek.Services;

/// <summary>A server-side download.</summary>
public class DownloadJob
{
    /// <summary>Gets the id.</summary>
    public string Id { get; } = Guid.NewGuid().ToString("N");

    /// <summary>Gets the title.</summary>
    public required string Title { get; init; }

    /// <summary>Gets the quality.</summary>
    public required string Quality { get; init; }

    /// <summary>Gets or sets the target file.</summary>
    public required string File { get; set; }

    /// <summary>Gets a value indicating whether the file is prepared for the visitor's own device.</summary>
    public bool ForDevice { get; init; }

    /// <summary>Gets a value indicating whether the logo is to be removed.</summary>
    public bool RemoveLogo { get; init; }

    /// <summary>Gets a value indicating whether black bars are to be cut off.</summary>
    public bool RemoveBars { get; init; }

    /// <summary>Gets or sets what is being done: load, analyse, clean or copy.</summary>
    public string Phase { get; set; } = "load";

    /// <summary>Gets or sets what was found and done to the picture.</summary>
    public string? Note { get; set; }

    /// <summary>Gets the user who asked for it.</summary>
    internal Guid Owner { get; init; }

    /// <summary>Gets or sets the time of completion.</summary>
    internal DateTime? Finished { get; set; }

    /// <summary>Gets or sets the state: queued, running, done, failed or cancelled.</summary>
    public string State { get; set; } = "queued";

    /// <summary>Gets or sets the progress in percent.</summary>
    public double Progress { get; set; }

    /// <summary>Gets or sets the bytes written.</summary>
    public long Bytes { get; set; }

    /// <summary>Gets or sets the error message.</summary>
    public string? Error { get; set; }

    /// <summary>Gets the entry.</summary>
    internal MediathekItem Item { get; init; } = new();

    /// <summary>Gets the stream.</summary>
    internal StreamSource Source { get; init; } = new();

    /// <summary>Gets the cancellation source.</summary>
    internal CancellationTokenSource Cancel { get; } = new();
}

/// <summary>Downloads files into the library folder on the server.</summary>
public class DownloadService : BackgroundService
{
    private const int Attempts = 5;
    private readonly ConcurrentDictionary<string, DownloadJob> _jobs = new(StringComparer.Ordinal);
    private readonly Channel<DownloadJob> _queue = System.Threading.Channels.Channel.CreateUnbounded<DownloadJob>();
    private readonly IHttpClientFactory _http;
    private readonly IMediaEncoder _encoder;
    private readonly ILibraryMonitor _monitor;
    private readonly ILogger<DownloadService> _logger;
    private readonly IServerConfigurationManager _config;
    private readonly string _workFolder;
    private readonly SemaphoreSlim _cleaning = new(1);
    private readonly Lock _lock = new();

    /// <summary>Initializes a new instance of the <see cref="DownloadService"/> class.</summary>
    /// <param name="http">HTTP client factory.</param>
    /// <param name="encoder">Media encoder, for the ffmpeg path.</param>
    /// <param name="monitor">Library monitor.</param>
    /// <param name="config">Server settings.</param>
    /// <param name="logger">Logger.</param>
    public DownloadService(IHttpClientFactory http, IMediaEncoder encoder, ILibraryMonitor monitor, IServerConfigurationManager config, ILogger<DownloadService> logger)
    {
        _http = http;
        _encoder = encoder;
        _monitor = monitor;
        _logger = logger;
        _config = config;
        _workFolder = Path.Combine(config.ApplicationPaths.CachePath, "mediathek-downloads");
    }

    /// <summary>Gets the jobs, newest last.</summary>
    public IEnumerable<DownloadJob> Jobs => _jobs.Values.OrderBy(j => j.State is "running" ? 0 : j.State is "queued" ? 1 : 2);

    /// <summary>Builds the file name for an entry.</summary>
    /// <param name="item">The entry.</param>
    /// <param name="source">The stream.</param>
    /// <returns>The file name with extension.</returns>
    public static string FileName(MediathekItem item, StreamSource source)
    {
        var date = item.Timestamp > 0 ? DateTimeOffset.FromUnixTimeSeconds(item.Timestamp).ToString(" (yyyy-MM-dd)", CultureInfo.InvariantCulture) : string.Empty;
        var extension = source.Container == "webm" ? ".webm" : ".mp4";
        return Clean(item.Title, 140) + date + string.Create(CultureInfo.InvariantCulture, $" - {source.Height}p") + extension;
    }

    /// <summary>Queues a download.</summary>
    /// <param name="item">The entry.</param>
    /// <param name="source">The stream.</param>
    /// <param name="logo">Whether to remove the broadcaster's logo.</param>
    /// <param name="bars">Whether to cut off black bars.</param>
    /// <param name="owner">The user.</param>
    /// <returns>The job.</returns>
    public DownloadJob Enqueue(MediathekItem item, StreamSource source, bool logo, bool bars, Guid owner)
    {
        var root = Plugin.Config.DownloadPath.Trim();
        if (root.Length == 0 || !Path.IsPathFullyQualified(root))
        {
            throw new InvalidOperationException("Es ist kein Download-Ordner eingestellt (Dashboard → Mediathek).");
        }

        if (!Directory.Exists(root))
        {
            throw new InvalidOperationException($"Der Download-Ordner {root} existiert nicht oder ist für Jellyfin nicht sichtbar.");
        }

        var file = Path.Combine(root, Clean(item.Topic.Length > 0 ? item.Topic : item.Channel, 100), FileName(item, source));
        var cleaned = Path.ChangeExtension(file, ".mkv");
        lock (_lock)
        {
            if (_jobs.Values.FirstOrDefault(j => (j.File == file || j.File == cleaned) && (j.State is "queued" or "running")) is { } active)
            {
                return active;
            }

            if (File.Exists(file) || (source.Container == "webm" && File.Exists(cleaned)))
            {
                throw new InvalidOperationException("Diese Datei ist schon vorhanden: " + file);
            }

            return Add(new DownloadJob { Title = item.Title, Quality = source.Label, File = file, Item = item, Source = source, RemoveLogo = logo, RemoveBars = bars, Owner = owner });
        }
    }

    /// <summary>Prepares a file on the server that the visitor then saves on their own device.</summary>
    /// <param name="item">The entry.</param>
    /// <param name="source">The stream.</param>
    /// <param name="logo">Whether to remove the broadcaster's logo.</param>
    /// <param name="bars">Whether to cut off black bars.</param>
    /// <param name="owner">The user.</param>
    /// <returns>The job.</returns>
    public DownloadJob Prepare(MediathekItem item, StreamSource source, bool logo, bool bars, Guid owner)
    {
        lock (_lock)
        {
            var mine = _jobs.Values.Where(j => j.ForDevice && j.Owner == owner && j.State is "queued" or "running" or "done").ToList();
            if (mine.Find(j => j.Item.Key == item.Key && j.Source.Key == source.Key && j.RemoveLogo == logo && j.RemoveBars == bars && j.ForDevice && j.Owner == owner) is { } same)
            {
                return same;
            }

            if (mine.Count(j => j.ForDevice && j.Owner == owner && j.State != "done") >= 3)
            {
                throw new InvalidOperationException("Es werden schon drei Dateien für dich vorbereitet. Bitte warte, bis eine fertig ist.");
            }

            return Add(new DownloadJob
            {
                Title = item.Title, Quality = source.Label, Item = item, Source = source, RemoveLogo = logo, RemoveBars = bars, Owner = owner, ForDevice = true,
                File = Path.Combine(_workFolder, Guid.NewGuid().ToString("N"), FileName(item, source))
            });
        }
    }

    /// <summary>Gets a job.</summary>
    /// <param name="id">The id.</param>
    /// <returns>The job, or null.</returns>
    public DownloadJob? Get(string id) => _jobs.GetValueOrDefault(id);

    private DownloadJob Add(DownloadJob job)
    {
        _jobs[job.Id] = job;
        _queue.Writer.TryWrite(job);
        return job;
    }

    /// <summary>Cancels a running job or removes a finished one from the list.</summary>
    /// <param name="id">The job id.</param>
    /// <returns>False when the job is unknown.</returns>
    public bool Remove(string id)
    {
        if (!_jobs.TryGetValue(id, out var job))
        {
            return false;
        }

        if (job.State is "queued" or "running")
        {
            job.Cancel.Cancel();
            if (job.State == "queued")
            {
                job.State = "cancelled";
            }
        }
        else
        {
            Forget(job);
        }

        return true;
    }

    /// <inheritdoc />
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Left over from before a restart; nobody can fetch these files any more.
            if (Directory.Exists(_workFolder))
            {
                Directory.Delete(_workFolder, true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Kann {Folder} nicht aufräumen", _workFolder);
        }

        return Task.WhenAll(WorkAsync(stoppingToken), TidyAsync(stoppingToken));
    }

    /// <summary>Prepared files are kept for a day.</summary>
    private async Task TidyAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            foreach (var job in _jobs.Values.Where(j => j.ForDevice && j.Finished < DateTime.UtcNow.AddDays(-1)))
            {
                Forget(job);
            }
        }
    }

    private void Forget(DownloadJob job)
    {
        _jobs.TryRemove(job.Id, out _);
        if (job.ForDevice)
        {
            DeleteFolder(Path.GetDirectoryName(job.File)!);
        }
    }

    private void DeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Kann {Folder} nicht löschen", folder);
        }
    }

    private static string Clean(string name, int max)
    {
        // Also avoid characters Windows clients cannot read over SMB.
        var cleaned = string.Concat(name.Select(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c, StringComparison.Ordinal) ? ' ' : c));
        cleaned = string.Join(' ', cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim('.', ' ');
        cleaned = cleaned.Length > max ? cleaned[..max].Trim('.', ' ') : cleaned;
        return cleaned.Length == 0 ? "Ohne Titel" : cleaned;
    }

    private static void CheckSpace(string folder, long needed)
    {
        // The drive with the longest matching mount point holds the folder.
        var drive = DriveInfo.GetDrives()
            .Where(d => d.IsReady && (folder + "/").StartsWith(d.Name.TrimEnd('/') + "/", StringComparison.Ordinal))
            .MaxBy(d => d.Name.Length);
        if (drive is not null && drive.AvailableFreeSpace < needed + (512L << 20))
        {
            throw new IOException(string.Create(CultureInfo.InvariantCulture, $"Zu wenig Speicherplatz: {needed >> 20} MB nötig, {drive.AvailableFreeSpace >> 20} MB frei."));
        }
    }

    private async Task WorkAsync(CancellationToken stoppingToken)
    {
        using var slots = new SemaphoreSlim(Math.Clamp(Plugin.Config.ParallelDownloads, 1, 6));
        var running = new List<Task>();
        await foreach (var job in _queue.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            await slots.WaitAsync(stoppingToken).ConfigureAwait(false);
            if (job.Cancel.IsCancellationRequested)
            {
                slots.Release();
                continue;
            }

            running.RemoveAll(t => t.IsCompleted);
            running.Add(RunAsync(job, slots, stoppingToken));
        }

        await Task.WhenAll(running).ConfigureAwait(false);
    }

    private async Task RunAsync(DownloadJob job, SemaphoreSlim slots, CancellationToken stoppingToken)
    {
        var loading = true;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, job.Cancel.Token);
        // Pictures are reworked in the cache folder; the library may be on a slow drive.
        var clean = job.RemoveLogo || job.RemoveBars;
        var work = Path.Combine(_workFolder, job.Id);
        var part = clean ? Path.Combine(work, "original") : job.File + ".part";
        var placed = job.File + ".part";
        job.State = "running";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(job.File)!);
            Directory.CreateDirectory(Path.GetDirectoryName(part)!);
            if (job.Source.Container == "hls")
            {
                await RemuxAsync(job, part, linked.Token).ConfigureAwait(false);
            }
            else
            {
                await CopyAsync(job, part, linked.Token).ConfigureAwait(false);
            }

            // The next download may start while this picture is being reworked.
            slots.Release();
            loading = false;
            if (clean)
            {
                part = await CleanAsync(job, part, linked.Token).ConfigureAwait(false);
                job.Phase = "copy";
                CheckSpace(Path.GetDirectoryName(job.File)!, new FileInfo(part).Length);
                placed = job.File + ".part";
                await PlaceAsync(part, placed, linked.Token).ConfigureAwait(false);
                part = placed;
            }

            File.Move(part, job.File, false);
            job.Bytes = new FileInfo(job.File).Length;
            if (!job.ForDevice)
            {
                await SubtitlesAsync(job, linked.Token).ConfigureAwait(false);
            }

            job.Progress = 100;
            job.Finished = DateTime.UtcNow;
            job.State = "done";
            _logger.LogInformation("Mediathek-Download fertig: {File}", job.File);
            if (!job.ForDevice)
            {
                _monitor.ReportFileSystemChanged(job.File);
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            job.State = "cancelled";
            Drop(job, part, placed);
        }
        catch (Exception ex)
        {
            job.State = "failed";
            job.Error = ex.Message;
            Drop(job, part, placed);
            _logger.LogError(ex, "Mediathek-Download fehlgeschlagen: {File}", job.File);
        }
        finally
        {
            if (loading)
            {
                slots.Release();
            }

            DeleteFolder(work);
        }
    }

    private void Drop(DownloadJob job, params string[] files)
    {
        foreach (var file in files.Where(File.Exists))
        {
            Delete(file);
        }

        if (job.ForDevice)
        {
            DeleteFolder(Path.GetDirectoryName(job.File)!);
        }
    }

    private static async Task PlaceAsync(string from, string to, CancellationToken ct)
    {
        var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, true);
        await using (source.ConfigureAwait(false))
        {
            var target = new FileStream(to, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, true);
            await using (target.ConfigureAwait(false))
            {
                await source.CopyToAsync(target, 1 << 20, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Removes logo and bars. A picture that cannot be reworked is kept as it was sent.</summary>
    /// <returns>The file to use.</returns>
    private async Task<string> CleanAsync(DownloadJob job, string original, CancellationToken ct)
    {
        job.Phase = "wait";
        job.Progress = 0;
        await _cleaning.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            job.Phase = "analyse";
            var cleaner = new PictureCleaner(_encoder.EncoderPath, _encoder.ProbePath);
            var report = await cleaner.AnalyseAsync(original, p => job.Progress = Math.Round(p * 100, 1), ct).ConfigureAwait(false);
            var logo = job.RemoveLogo ? report.Logo : null;
            var picture = job.RemoveBars && report.HasBars ? report.Picture : null;
            var name = report.Station is null ? "Senderlogo" : "Logo von " + report.Station;
            var parts = new List<string>();
            if (job.RemoveLogo)
            {
                parts.Add(logo is null ? "kein Senderlogo gefunden" : name + " entfernt");
            }

            if (job.RemoveBars)
            {
                parts.Add(picture is null ? "keine schwarzen Balken" : string.Create(CultureInfo.InvariantCulture, $"Balken abgeschnitten ({picture[2] - picture[0]}×{picture[3] - picture[1]})"));
            }

            if (logo is null && picture is null)
            {
                job.Note = string.Join(", ", parts) + " – Bild unverändert";
                return original;
            }

            job.Note = logo is null ? "Balken gefunden" : name + " erkannt";
            job.Phase = "clean";
            job.Progress = 0;
            CheckSpace(Path.GetDirectoryName(original)!, new FileInfo(original).Length * 2);
            var webm = job.Source.Container == "webm";
            var target = original + ".clean";
            void Report(double p) => job.Progress = Math.Round(p * 100, 1);
            var share = await EncodeAsync(cleaner, original, target, webm ? "matroska" : "mp4", logo, picture, Report, ct).ConfigureAwait(false);
            Delete(original);
            if (webm)
            {
                job.File = Path.ChangeExtension(job.File, ".mkv"); // the new picture is H.264, which WebM does not allow
            }

            _logger.LogInformation("Bild bereinigt: {Title}: {What}, Logo in {Share:P0} der Bilder", job.Title, string.Join(", ", parts), share);
            job.Note = string.Join(", ", parts);
            return target;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "Bild von {Title} nicht bereinigt", job.Title);
            Delete(original + ".clean");
            job.Note = "Bild konnte nicht bearbeitet werden, Original behalten: " + ex.Message;
            return original;
        }
        finally
        {
            _cleaning.Release();
        }
    }

    private async Task<double> EncodeAsync(PictureCleaner cleaner, string from, string to, string format, LogoMap? logo, int[]? picture, Action<double> report, CancellationToken ct)
    {
        if (_config.GetConfiguration<EncodingOptions>("encoding").HardwareAccelerationType == HardwareAccelerationType.nvenc)
        {
            try
            {
                return await cleaner.CleanAsync(from, to, format, logo, picture, true, report, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException && !ct.IsCancellationRequested)
            {
                _logger.LogWarning("Grafikkarte nicht nutzbar, rechne auf dem Prozessor: {Reason}", ex.Message);
            }
        }

        return await cleaner.CleanAsync(from, to, format, logo, picture, false, report, ct).ConfigureAwait(false);
    }

    private async Task CopyAsync(DownloadJob job, string part, CancellationToken ct)
    {
        Delete(part);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var offset = File.Exists(part) ? new FileInfo(part).Length : 0;
                using var request = new HttpRequestMessage(HttpMethod.Get, job.Source.Url);
                if (offset > 0)
                {
                    request.Headers.Range = new RangeHeaderValue(offset, null);
                }

                using var response = await _http.CreateClient(NamedClient.Default).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    throw new InvalidOperationException($"Der Sender liefert die Datei nicht aus (HTTP {(int)response.StatusCode}); sie ist abgelaufen oder regional gesperrt.");
                }

                response.EnsureSuccessStatusCode();
                if (response.StatusCode != HttpStatusCode.PartialContent)
                {
                    offset = 0;
                }

                var total = response.Content.Headers.ContentLength + offset;
                if (total is { } size)
                {
                    CheckSpace(Path.GetDirectoryName(part)!, size - offset);
                }

                var target = new FileStream(part, offset > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20, true);
                await using (target.ConfigureAwait(false))
                {
                    var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    var buffer = new byte[1 << 20];
                    job.Bytes = offset;
                    while (true)
                    {
                        // A stalled connection must not block the queue forever.
                        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        stall.CancelAfter(TimeSpan.FromSeconds(60));
                        int read;
                        try
                        {
                            read = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            throw new IOException("Verbindung hängt.");
                        }

                        if (read == 0)
                        {
                            break;
                        }

                        await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        job.Bytes += read;
                        job.Progress = total > 0 ? Math.Round(job.Bytes * 100d / total.Value, 1) : 0;
                    }
                }

                if (total is not null && job.Bytes != total)
                {
                    throw new IOException("Download unvollständig.");
                }

                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException && attempt < Attempts && !ex.Message.StartsWith("Zu wenig", StringComparison.Ordinal))
            {
                _logger.LogInformation("Download unterbrochen ({Reason}), Versuch {Attempt}", ex.Message, attempt + 1);
                await Task.Delay(TimeSpan.FromSeconds(3 * attempt), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task RemuxAsync(DownloadJob job, string part, CancellationToken ct)
    {
        CheckSpace(Path.GetDirectoryName(part)!, (job.Source.Bitrate ?? 5_000_000) / 8L * job.Item.Duration);
        string? playlist = null;
        var input = job.Source.Url;
        if (job.Source.Playlist is not null)
        {
            input = playlist = part + ".m3u8";
            await File.WriteAllTextAsync(playlist, job.Source.Playlist, ct).ConfigureAwait(false);
        }

        try
        {
            var start = new ProcessStartInfo(_encoder.EncoderPath) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var arg in new[]
            {
                "-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-protocol_whitelist", "file,http,https,tcp,tls,crypto",
                "-i", input, "-map", "0:v:0", "-map", "0:a:0?", "-c", "copy", "-movflags", "+faststart", "-progress", "pipe:1", "-f", "mp4", part
            })
            {
                start.ArgumentList.Add(arg);
            }

            using var process = Process.Start(start) ?? throw new InvalidOperationException("ffmpeg startet nicht.");
            using var kill = ct.Register(() =>
            {
                try
                {
                    process.Kill(true);
                }
                catch (InvalidOperationException)
                {
                    // already finished
                }
            });
            var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
            while (await process.StandardOutput.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
            {
                if (line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line.AsSpan(12), CultureInfo.InvariantCulture, out var us) && job.Item.Duration > 0)
                {
                    job.Progress = Math.Clamp(Math.Round(us / 10_000d / job.Item.Duration, 1), 0, 99.9);
                }
                else if (line.StartsWith("total_size=", StringComparison.Ordinal) && long.TryParse(line.AsSpan(11), CultureInfo.InvariantCulture, out var size))
                {
                    job.Bytes = size;
                }
            }

            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var message = await errors.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException("ffmpeg: " + message.Trim()[..Math.Min(400, message.Trim().Length)]);
            }
        }
        finally
        {
            if (playlist is not null)
            {
                Delete(playlist);
            }
        }
    }

    private async Task SubtitlesAsync(DownloadJob job, CancellationToken ct)
    {
        foreach (var subtitle in job.Item.Subtitles)
        {
            try
            {
                var data = await _http.CreateClient(NamedClient.Default).GetByteArrayAsync(new Uri(subtitle.Url), ct).ConfigureAwait(false);
                var name = Path.ChangeExtension(job.File, null) + "." + (subtitle.Language is "deu" or "de" ? "de" : subtitle.Language) + (subtitle.Forced ? ".forced" : string.Empty) + ".vtt";
                await File.WriteAllBytesAsync(name, data, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                _logger.LogInformation("Untertitel nicht geladen: {Reason}", ex.Message);
            }
        }
    }

    private void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Kann {Path} nicht löschen", path);
        }
    }
}
