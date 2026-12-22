using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.Mediathek.Services;

/// <summary>Keeps the channel's folders filled; shown among Jellyfin's scheduled tasks.</summary>
public class Warmer : IScheduledTask
{
    private readonly ItemPublisher _publisher;
    private readonly Vocabulary _vocabulary;
    private readonly MediathekStore _store;
    private readonly Archive _archive;

    /// <summary>Initializes a new instance of the <see cref="Warmer"/> class.</summary>
    /// <param name="publisher">Item publisher.</param>
    /// <param name="vocabulary">Known programmes.</param>
    /// <param name="store">Entry store.</param>
    /// <param name="archive">Old programmes.</param>
    public Warmer(ItemPublisher publisher, Vocabulary vocabulary, MediathekStore store, Archive archive)
    {
        _publisher = publisher;
        _vocabulary = vocabulary;
        _store = store;
        _archive = archive;
    }

    /// <inheritdoc />
    public string Name => "Mediathek aktualisieren";

    /// <inheritdoc />
    public string Key => "MediathekRefresh";

    /// <inheritdoc />
    public string Description => "Lädt neue Sendungen, Bilder und die Liste der Sendungen von A bis Z.";

    /// <inheritdoc />
    public string Category => "Mediathek";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        await _vocabulary.RefreshAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        await _archive.ExploreAsync(150).WaitAsync(cancellationToken).ConfigureAwait(false);
        progress.Report(20);
        await _publisher.PrepareAsync(cancellationToken).ConfigureAwait(false);
        progress.Report(70);

        // The first round leaves entries whose streams took too long; by now they are known.
        await Task.Delay(TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
        _store.Bump();
        await _publisher.PrepareAsync(cancellationToken).ConfigureAwait(false);
        progress.Report(100);
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
    [
        new TaskTriggerInfo { Type = TaskTriggerInfoType.StartupTrigger },
        new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(4).Ticks }
    ];
}
