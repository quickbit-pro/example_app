using Microsoft.Extensions.Options;
using NeoBanking.Infrastructure.Tandem;

namespace NeoBanking.Api.Support.Tandem;

public sealed class TandemSupportDispatcher(
    IServiceScopeFactory scopeFactory, IOptions<TandemOptions> options, ILogger<TandemSupportDispatcher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.CanSend) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            var wait = TimeSpan.FromSeconds(5);
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                wait = await scope.ServiceProvider.GetRequiredService<TandemSupportSender>().SendDueAsync(stoppingToken) ?? wait;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Sending support messages to Tandem failed.");
            }

            try { await Task.Delay(wait, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
