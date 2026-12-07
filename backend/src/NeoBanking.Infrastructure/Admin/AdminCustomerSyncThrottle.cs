using Microsoft.Extensions.Options;

namespace NeoBanking.Infrastructure.Admin;

/// <summary>
/// Process-wide pacing for the customer sync worker's platform calls.
/// </summary>
/// <remarks>
/// Requests are spaced evenly so the worker never exceeds
/// <see cref="AdminCustomerSyncOptions.PlatformRequestsPerMinute"/>, however
/// many customers or parallel fetches a pass has. When the platform answers
/// 429/503, <see cref="ReportThrottled"/> opens a pause (Retry-After, bounded,
/// with a fallback); while it lasts no permit is granted and the worker stops
/// its pass until the pause ends.
/// </remarks>
public sealed class AdminCustomerSyncThrottle
{
    private readonly AdminCustomerSyncOptions settings;
    private readonly TimeProvider clock;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly object gate = new();
    private DateTimeOffset nextSlot = DateTimeOffset.MinValue;
    private DateTimeOffset pausedUntil = DateTimeOffset.MinValue;

    /// <param name="delay">Test seam for waiting; defaults to a timer on <paramref name="timeProvider"/>.</param>
    public AdminCustomerSyncThrottle(
        IOptions<AdminCustomerSyncOptions>? options = null,
        TimeProvider? timeProvider = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        settings = options?.Value ?? new();
        clock = timeProvider ?? TimeProvider.System;
        this.delay = delay ?? ((wait, ct) => Task.Delay(wait, clock, ct));
    }

    /// <summary>Time left in the current pause, or zero.</summary>
    public TimeSpan RemainingPause
    {
        get
        {
            lock (gate)
            {
                var left = pausedUntil - clock.GetUtcNow();
                return left > TimeSpan.Zero ? left : TimeSpan.Zero;
            }
        }
    }

    public bool IsPaused => RemainingPause > TimeSpan.Zero;

    /// <summary>
    /// Waits for the next request slot. Returns false, without waiting out the
    /// pause, when the platform has asked us to back off.
    /// </summary>
    public async Task<bool> TryAcquireAsync(CancellationToken cancellationToken)
    {
        TimeSpan wait;
        lock (gate)
        {
            var now = clock.GetUtcNow();
            if (pausedUntil > now)
            {
                return false;
            }

            var slot = nextSlot > now ? nextSlot : now;
            nextSlot = slot + settings.PlatformRequestSpacing;
            wait = slot - now;
        }

        if (wait > TimeSpan.Zero)
        {
            await delay(wait, cancellationToken);
        }

        return !IsPaused;
    }

    /// <summary>Records a 429/503 and returns the pause it opened.</summary>
    public TimeSpan ReportThrottled(TimeSpan? retryAfter)
    {
        var pause = settings.ThrottlePause(retryAfter);
        lock (gate)
        {
            var until = clock.GetUtcNow() + pause;
            if (until > pausedUntil) pausedUntil = until;
            if (pausedUntil > nextSlot) nextSlot = pausedUntil;
        }

        return pause;
    }
}
