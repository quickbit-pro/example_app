#nullable enable
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using NeoBanking.Domain.Entities;

namespace NeoBanking.Infrastructure.Tandem;

/// <summary>
/// Queues every new support message for Tandem in the same save that stores it, wherever it was
/// created. Messages that came from Tandem already carry a Tandem id and are left alone.
/// </summary>
public sealed class TandemSupportQueueInterceptor(IOptions<TandemOptions> options) : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Queue(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Queue(eventData.Context);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    private void Queue(DbContext? context)
    {
        if (context is null || !options.Value.CanSend) return;
        var now = DateTimeOffset.UtcNow;
        foreach (var entry in context.ChangeTracker.Entries<SupportTicketMessage>())
        {
            if (entry.State != EntityState.Added) continue;
            var message = entry.Entity;
            if (message.TandemSyncStatus is not null || message.TandemMessageId is not null) continue;
            message.TandemSyncStatus = TandemSyncStatuses.Pending;
            message.TandemNextAttemptAt = now;
        }
    }
}
