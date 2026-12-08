namespace NeoBanking.Infrastructure.Admin;

public sealed class AdminCustomerSyncOptions
{
    public const string SectionName = "AdminCustomerSync";
    public int RefreshMinutes { get; set; } = 15;
    public int InitialBackoffMinutes { get; set; } = 2;
    public int MaxBackoffMinutes { get; set; } = 60;

    /// <summary>
    /// Global ceiling for the worker's platform calls. The platform allows
    /// 1200 requests/minute per API key, shared with live customer traffic.
    /// </summary>
    public int PlatformRequestsPerMinute { get; set; } = 300;

    /// <summary>Pause after a 429/503 that carries no usable Retry-After.</summary>
    public int ThrottleFallbackSeconds { get; set; } = 60;

    /// <summary>Upper bound on any pause, however long the Retry-After asks for.</summary>
    public int ThrottleMaxPauseSeconds { get; set; } = 600;

    public TimeSpan PlatformRequestSpacing =>
        TimeSpan.FromTicks(TimeSpan.TicksPerMinute / Math.Clamp(PlatformRequestsPerMinute, 1, 1200));

    public TimeSpan ThrottlePause(TimeSpan? retryAfter)
    {
        var max = TimeSpan.FromSeconds(Math.Clamp(ThrottleMaxPauseSeconds, 1, 3600));
        var pause = retryAfter ?? TimeSpan.FromSeconds(Math.Clamp(ThrottleFallbackSeconds, 1, 3600));
        if (pause < TimeSpan.FromSeconds(1)) pause = TimeSpan.FromSeconds(1);
        return pause > max ? max : pause;
    }

    public int BudgetsReprobeMinutes { get; set; } = 360;

    public TimeSpan BudgetsReprobeInterval => TimeSpan.FromMinutes(Math.Clamp(BudgetsReprobeMinutes, 1, 10080));

    public TimeSpan RefreshInterval => TimeSpan.FromMinutes(Math.Clamp(RefreshMinutes, 1, 1440));
    public TimeSpan Backoff(int failures) => TimeSpan.FromMinutes(Math.Min(
        Math.Clamp(MaxBackoffMinutes, 1, 1440),
        Math.Clamp(InitialBackoffMinutes, 1, 1440) * Math.Pow(2, Math.Clamp(failures - 1, 0, 20))));
}
