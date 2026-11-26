using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NeoBanking.Application.Interfaces;
using NeoBanking.Domain.Entities;
using NeoBanking.Infrastructure.Email;
using NeoBanking.Infrastructure.Persistence;

namespace NeoBanking.Api.Auth;

/// <summary>
/// Copies the platform's sign-up blocklist into this installation's database and into
/// <see cref="BlockedEmailDomains"/>. The database copy is what survives a restart while
/// the platform is unreachable; sign-up itself only ever reads memory.
/// </summary>
public sealed class BlockedEmailDomainSync(
    IServiceScopeFactory scopes,
    IOptions<EmailOptions> options,
    ILogger<BlockedEmailDomainSync> logger) : BackgroundService
{
    public const string UpstreamPath = "/api/v2/blocked-email-domains";

    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var hours = options.Value.BlockedDomainSyncHours;
        if (hours <= 0 || !options.Value.BlockDisposableSignupDomains) return;

        // Sign-ups in the first seconds are covered by the stored copy, loaded first.
        await RunAsync(LoadStoredAsync, "load", stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            var synced = await RunAsync(SyncAsync, "sync", stoppingToken);
            try { await Task.Delay(synced ? TimeSpan.FromHours(hours) : RetryAfterFailure, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task<bool> RunAsync(
        Func<NeoBankingDbContext, IHoppaClient, CancellationToken, Task<int?>> step, string name, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var count = await step(
                scope.ServiceProvider.GetRequiredService<NeoBankingDbContext>(),
                scope.ServiceProvider.GetRequiredService<IHoppaClient>(), ct);
            if (count is null)
            {
                logger.LogWarning("Blocked email domain {Step} did not return a list; keeping the current one.", name);
                return false;
            }
            logger.LogInformation("Blocked email domain {Step} finished with {Count} domains.", name, count);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        catch (Exception exception)
        {
            logger.LogError(exception, "Blocked email domain {Step} failed; keeping the current list.", name);
            return false;
        }
    }

    public static async Task<int?> LoadStoredAsync(NeoBankingDbContext db, IHoppaClient _, CancellationToken ct) =>
        BlockedEmailDomains.ReplaceSynced(
            await db.BlockedEmailDomains.AsNoTracking().Select(row => row.Domain).ToListAsync(ct));

    /// <summary>
    /// Makes the stored copy equal to the platform's list, then publishes it. Returns null,
    /// changing nothing, when the platform fails or sends no domains: an empty answer is
    /// far more likely a fault than a decision to unblock every provider.
    /// </summary>
    public static async Task<int?> SyncAsync(NeoBankingDbContext db, IHoppaClient client, CancellationToken ct)
    {
        var result = await client.SendAsync<object?, JsonElement?>(new HoppaRequest<object?>
        {
            Method = HttpMethod.Get,
            Path = UpstreamPath,
            SuppressPayloadLogging = true,
            FailureCode = "auth.blocked_domains.sync_failed",
            FailureMessage = "The blocked email domain list could not be read."
        }, ct);
        if (!result.IsSuccess || result.Value is not { ValueKind: JsonValueKind.Object } body ||
            !body.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("domains", out var list) || list.ValueKind != JsonValueKind.Array) return null;

        var incoming = list.EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String ? BlockedEmailDomains.Normalize(item.GetString()!) : null)
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        if (incoming.Count == 0) return null;

        var stored = await db.BlockedEmailDomains.ToListAsync(ct);
        db.BlockedEmailDomains.RemoveRange(stored.Where(row => !incoming.Contains(row.Domain)));
        var known = stored.Select(row => row.Domain).ToHashSet(StringComparer.Ordinal);
        var now = DateTimeOffset.UtcNow;
        db.BlockedEmailDomains.AddRange(incoming.Where(domain => !known.Contains(domain))
            .Select(domain => new BlockedEmailDomain { Domain = domain, SyncedAt = now }));
        await db.SaveChangesAsync(ct);
        return BlockedEmailDomains.ReplaceSynced(incoming);
    }
}
