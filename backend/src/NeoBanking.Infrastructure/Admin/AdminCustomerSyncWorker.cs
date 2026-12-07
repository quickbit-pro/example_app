using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NeoBanking.Infrastructure.Persistence;

namespace NeoBanking.Infrastructure.Admin;

public sealed class AdminCustomerSyncWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<AdminCustomerSyncWorker> logger,
    AdminCustomerSyncThrottle? throttle = null) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var dbContext = scope.ServiceProvider.GetRequiredService<NeoBankingDbContext>();
                var syncService = scope.ServiceProvider.GetRequiredService<IAdminCustomerSyncService>();
                var companyIds = await dbContext.CompanyInstallations
                    .AsNoTracking()
                    .Where(company => company.Status != "disabled")
                    .Select(company => company.Id)
                    .ToListAsync(stoppingToken);

                foreach (var companyId in companyIds)
                {
                    // Stop the pass across companies too: they share one API key.
                    if (throttle?.IsPaused == true) break;
                    await syncService.SyncCompanyAsync(companyId, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Customer operations reconciliation failed.");
            }

            await Task.Delay(NextDelay(throttle), stoppingToken);
        }
    }

    /// <summary>
    /// After a throttled pass, resume as soon as the (bounded) Retry-After
    /// pause ends instead of waiting a full interval; otherwise wait the interval.
    /// </summary>
    public static TimeSpan NextDelay(AdminCustomerSyncThrottle? throttle) =>
        throttle?.RemainingPause is { } pause && pause > TimeSpan.Zero ? pause : Interval;
}
