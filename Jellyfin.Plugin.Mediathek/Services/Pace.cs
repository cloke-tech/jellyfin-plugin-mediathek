namespace Jellyfin.Plugin.Mediathek.Services;

/// <summary>Lets a few requests through at once and the rest at a steady rate.</summary>
/// <param name="burst">Requests allowed at once after a rest.</param>
/// <param name="perSecond">Steady rate.</param>
public class Pace(int burst, double perSecond)
{
    private readonly TimeSpan _gap = TimeSpan.FromSeconds(1 / perSecond);
    private readonly Lock _lock = new();
    private DateTime _next = DateTime.MinValue;
    private DateTime _paused = DateTime.MinValue;

    /// <summary>Waits for a turn.</summary>
    /// <param name="urgent">Whether someone is waiting for this one; it then goes ahead of all others.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task WaitAsync(bool urgent, CancellationToken ct)
    {
        TimeSpan wait;
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            var earliest = now - (_gap * burst);
            _next = (_next < earliest ? earliest : _next) + _gap;
            wait = (urgent ? _paused : _next) - now;
        }

        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Lets nothing through for a while.</summary>
    /// <param name="time">How long.</param>
    public void Pause(TimeSpan time)
    {
        lock (_lock)
        {
            var until = DateTime.UtcNow + time;
            _next = _next > until ? _next : until;
            _paused = until;
        }
    }
}
