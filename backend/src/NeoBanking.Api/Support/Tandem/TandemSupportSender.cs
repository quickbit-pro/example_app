using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NeoBanking.Domain.Entities;
using NeoBanking.Infrastructure.Persistence;
using NeoBanking.Infrastructure.Tandem;

namespace NeoBanking.Api.Support.Tandem;

/// <summary>
/// Sends queued support messages to Tandem. A ticket's first message opens a Tandem ticket and its
/// thread; later messages are replies in that thread, which is how Tandem replies find their way
/// back to the ticket.
/// </summary>
public sealed class TandemSupportSender(
    NeoBankingDbContext db, ITandemClient tandem, IOptions<TandemOptions> options, ILogger<TandemSupportSender> logger)
{
    internal const string AdminPrefix = "[Reply sent to the customer from the app admin panel]\n\n";
    private static readonly TimeSpan WaitForOpener = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PauseOnCredentialProblem = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PauseOnRateLimit = TimeSpan.FromMinutes(1);

    /// <summary>Sends what is due. Returns how long the caller should wait before calling again, if Tandem asked for that.</summary>
    public async Task<TimeSpan?> SendDueAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.CanSend) return null;
        var now = DateTimeOffset.UtcNow;
        // Not tracked: results are written with targeted updates, so a ticket the customer is replying to
        // at the same moment is never overwritten and its revision is never touched.
        var due = await db.SupportTicketMessages.AsNoTrackingWithIdentityResolution()
            .Include(x => x.Ticket!).ThenInclude(x => x.User)
            .Where(x => x.TandemSyncStatus == TandemSyncStatuses.Pending &&
                        (x.TandemNextAttemptAt == null || x.TandemNextAttemptAt <= now))
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Take(25)
            .ToListAsync(cancellationToken);

        // Support works with the platform's user number, not this app's own account id.
        var userIds = due.Select(x => x.Ticket!.UserId).Distinct().ToList();
        var platformUserIds = (await db.ProviderMappings.AsNoTracking()
                .Where(m => userIds.Contains(m.InternalEntityId) && m.InternalEntityType == "user" &&
                            m.Provider == "hoppa" && m.ProviderEntityType == "user")
                .Select(m => new { m.CompanyInstallationId, m.InternalEntityId, m.ProviderEntityId })
                .ToListAsync(cancellationToken))
            .GroupBy(m => (m.CompanyInstallationId, m.InternalEntityId))
            // An account with two mappings is ambiguous: send the app's own id rather than guess.
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single().ProviderEntityId);

        foreach (var message in due)
        {
            var ticket = message.Ticket!;
            platformUserIds.TryGetValue((ticket.CompanyInstallationId, ticket.UserId), out var platformUserId);
            try
            {
                if (ticket.TandemMessageId is null)
                {
                    if (await EarlierMessageIsQueuedAsync(message, cancellationToken))
                    {
                        // The ticket's first message opens the thread; this one follows it.
                        await DeferAsync(message, now + WaitForOpener, cancellationToken);
                        continue;
                    }
                    var created = await tandem.CreateRequestAsync(TandemSupportPayloads.Request(ticket, message, options.Value.Service, platformUserId), cancellationToken);
                    await db.SupportTickets.Where(x => x.Id == ticket.Id).ExecuteUpdateAsync(set => set
                        .SetProperty(x => x.TandemSubmissionId, created.SubmissionId)
                        .SetProperty(x => x.TandemMessageId, created.MessageId), cancellationToken);
                    ticket.TandemSubmissionId = created.SubmissionId;
                    ticket.TandemMessageId = created.MessageId;
                    await MarkSentAsync(message, created.MessageId, cancellationToken);
                }
                else
                {
                    var id = await tandem.PostMessageAsync(TandemSupportPayloads.Reply(ticket, message, platformUserId), cancellationToken);
                    await MarkSentAsync(message, id, cancellationToken);
                }
            }
            catch (TandemApiException exception) when (exception.IsRateLimited)
            {
                return PauseOnRateLimit;
            }
            catch (TandemApiException exception) when (exception.IsCredentialProblem)
            {
                // Every queued message would fail the same way. Keep them queued and say so loudly:
                // Tandem keys expire, and they stop working when their creator loses access.
                logger.LogError("Tandem rejected this installation's API key; support messages are queued until it is replaced. {Detail}", exception.Message);
                return PauseOnCredentialProblem;
            }
            catch (Exception exception) when (exception is TandemApiException or HttpRequestException or TaskCanceledException
                                              && !cancellationToken.IsCancellationRequested)
            {
                await RecordFailureAsync(message, exception, now, cancellationToken);
            }
        }
        return null;
    }

    private Task<bool> EarlierMessageIsQueuedAsync(SupportTicketMessage message, CancellationToken cancellationToken) =>
        db.SupportTicketMessages.AnyAsync(x =>
            x.TicketId == message.TicketId && x.TandemSyncStatus == TandemSyncStatuses.Pending &&
            (x.CreatedAt < message.CreatedAt || (x.CreatedAt == message.CreatedAt && x.Id.CompareTo(message.Id) < 0)),
            cancellationToken);

    private Task DeferAsync(SupportTicketMessage message, DateTimeOffset until, CancellationToken cancellationToken) =>
        db.SupportTicketMessages.Where(x => x.Id == message.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.TandemNextAttemptAt, until), cancellationToken);

    private Task MarkSentAsync(SupportTicketMessage message, string tandemMessageId, CancellationToken cancellationToken) =>
        db.SupportTicketMessages.Where(x => x.Id == message.Id).ExecuteUpdateAsync(set => set
            .SetProperty(x => x.TandemMessageId, tandemMessageId)
            .SetProperty(x => x.TandemSyncStatus, TandemSyncStatuses.Sent)
            .SetProperty(x => x.TandemAttemptCount, x => x.TandemAttemptCount + 1)
            .SetProperty(x => x.TandemNextAttemptAt, (DateTimeOffset?)null)
            .SetProperty(x => x.TandemError, (string?)null), cancellationToken);

    private async Task RecordFailureAsync(SupportTicketMessage message, Exception exception, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var attempts = message.TandemAttemptCount + 1;
        var permanent = exception is TandemApiException { IsPermanent: true };
        var failed = permanent || attempts >= Math.Max(1, options.Value.MaxAttempts);
        var error = exception.Message.Length <= 1000 ? exception.Message : exception.Message[..1000];
        // 30s, 1m, 2m … capped at one hour.
        var retryAt = now.AddSeconds(Math.Min(3600, 15 * Math.Pow(2, attempts)));
        await db.SupportTicketMessages.Where(x => x.Id == message.Id).ExecuteUpdateAsync(set => set
            .SetProperty(x => x.TandemSyncStatus, failed ? TandemSyncStatuses.Failed : TandemSyncStatuses.Pending)
            .SetProperty(x => x.TandemAttemptCount, attempts)
            .SetProperty(x => x.TandemNextAttemptAt, failed ? null : retryAt)
            .SetProperty(x => x.TandemError, error), cancellationToken);
        if (failed)
            logger.LogError("Support message {MessageId} of ticket {TicketId} was not delivered to Tandem and will not be retried: {Error}", message.Id, message.TicketId, error);
        else
            logger.LogWarning("Support message {MessageId} was not delivered to Tandem (attempt {Attempt}); it will be retried: {Error}", message.Id, attempts, error);
    }
}

public static class TandemSupportPayloads
{
    public static TandemCreateRequest Request(
        SupportTicket ticket, SupportTicketMessage message, string? service, string? platformUserId = null) => new(
        RequestId: ticket.Id.ToString(),
        What: Limit(ticket.Subject, 300),
        Body: Body(message),
        Importance: "normal",
        Service: string.IsNullOrWhiteSpace(service) ? null : Limit(service.Trim(), 300),
        EndUser: EndUser(ticket, platformUserId),
        Metafields: Metafields(ticket, message, platformUserId));

    public static TandemPostMessage Reply(SupportTicket ticket, SupportTicketMessage message, string? platformUserId = null) => new(
        RequestId: message.Id.ToString(),
        Body: Body(message),
        ParentMessageId: ticket.TandemMessageId!,
        EndUser: EndUser(ticket, platformUserId),
        Metafields: Metafields(ticket, message, platformUserId));

    /// <summary>The reference the customer sees in the app, so support can quote it back.</summary>
    public static string Reference(Guid ticketId)
    {
        var id = ticketId.ToString();
        return "#" + id[^8..].ToUpperInvariant();
    }

    private static string Body(SupportTicketMessage message) =>
        message.IsAdmin ? TandemSupportSender.AdminPrefix + message.Body : message.Body;

    /// <summary>
    /// The customer as support knows them: the platform's user number when the account has one,
    /// otherwise this app's own account id.
    /// </summary>
    private static TandemEndUser EndUser(SupportTicket ticket, string? platformUserId)
    {
        var name = ticket.User?.DisplayName?.Trim();
        var email = ticket.User?.Email?.Trim();
        return new TandemEndUser(
            string.IsNullOrWhiteSpace(platformUserId) ? ticket.UserId.ToString() : Limit(platformUserId.Trim(), 200),
            string.IsNullOrEmpty(name) ? null : Limit(name, 200),
            // Tandem rejects the whole call for an address it does not accept, so only plain ones are sent.
            string.IsNullOrEmpty(email) || email.Length > 254 || !PlainEmail().IsMatch(email) ? null : email);
    }

    private static Dictionary<string, string> Metafields(SupportTicket ticket, SupportTicketMessage message, string? platformUserId)
    {
        var fields = new Dictionary<string, string>
        {
            ["ticketId"] = ticket.Id.ToString(),
            ["ticketReference"] = Reference(ticket.Id),
            ["author"] = message.IsAdmin ? "app_admin" : "customer"
        };
        if (!string.IsNullOrWhiteSpace(ticket.Kind)) fields["ticketKind"] = ticket.Kind;
        // Kept alongside the platform number so an app account can still be found from a ticket.
        if (!string.IsNullOrWhiteSpace(platformUserId)) fields["appUserId"] = ticket.UserId.ToString();
        return fields;
    }

    private static string Limit(string value, int max) => value.Length <= max ? value : value[..max];

    private static System.Text.RegularExpressions.Regex PlainEmail() => EmailPattern;
    private static readonly System.Text.RegularExpressions.Regex EmailPattern =
        new(@"^[^\s@]+@[^\s@]+\.[^\s@]+$", System.Text.RegularExpressions.RegexOptions.Compiled);
}
