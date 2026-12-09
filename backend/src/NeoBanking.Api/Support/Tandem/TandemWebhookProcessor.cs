using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NeoBanking.Api.Notifications;
using NeoBanking.Domain.Entities;
using NeoBanking.Infrastructure.Persistence;

namespace NeoBanking.Api.Support.Tandem;

/// <summary>
/// Applies Tandem webhook events to support tickets. Tandem delivers at least once and in no
/// guaranteed order, so every step is safe to repeat: messages are keyed by their Tandem id and
/// status events older than the last applied one are ignored.
/// </summary>
public sealed class TandemWebhookProcessor(
    NeoBankingDbContext db, ITandemClient tandem, PushNotificationOutbox outbox, ILogger<TandemWebhookProcessor> logger)
{
    private const int MaxBody = 8000;
    private const int MaxThreadDepth = 8;

    /// <summary>Returns a short outcome for the delivery log; never throws for an event it can ignore.</summary>
    public async Task<string> HandleAsync(string eventName, string deliveryId, DateTimeOffset occurredAt, JsonElement data, CancellationToken cancellationToken)
    {
        return eventName switch
        {
            "message.created" => await MessageCreatedAsync(data, cancellationToken),
            "request.status_changed" => await StatusChangedAsync(deliveryId, occurredAt, data, cancellationToken),
            "request.progress_published" => await ProgressPublishedAsync(deliveryId, data, cancellationToken),
            _ => "ignored"
        };
    }

    private async Task<string> MessageCreatedAsync(JsonElement data, CancellationToken cancellationToken)
    {
        if (!data.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) return "ignored";
        var id = Text(message, "id");
        var parentId = Text(message, "parentMessageId");
        // "conversation" is this app's own key: those messages are already stored here.
        if (id is null || parentId is null || Text(message, "authorKind") == "conversation") return "ignored";
        if (message.TryGetProperty("deleted", out var deleted) && deleted.ValueKind == JsonValueKind.True) return "ignored";

        var ticketId = await TicketForThreadAsync(parentId, cancellationToken);
        if (ticketId is null) return "ignored";

        var body = WithAttachmentNotes(Text(message, "body"), message);
        if (body is null) return "ignored";
        var createdAt = message.TryGetProperty("createdAt", out var created) && created.TryGetDateTimeOffset(out var at) &&
                        at <= DateTimeOffset.UtcNow ? at : DateTimeOffset.UtcNow;
        return await AddSupportMessageAsync(ticketId.Value, id, body, createdAt, Change.Reply, null, cancellationToken);
    }

    private async Task<string> StatusChangedAsync(string deliveryId, DateTimeOffset occurredAt, JsonElement data, CancellationToken cancellationToken)
    {
        var ticketId = await TicketForRequestAsync(data, cancellationToken);
        if (ticketId is null) return "ignored";
        // Completed, closed and cancelled end the ticket for the customer. "postponed" is also final in
        // Tandem but the customer's question is still open, so only its comment is passed on.
        var resolves = Text(data, "toStatus") is "completed" or "closed" or "cancelled";
        var comment = Clean(Text(data, "closingMessage"));
        if (!resolves && comment is null) return "ignored";
        return await AddSupportMessageAsync(
            ticketId.Value, $"closing:{deliveryId}", comment, DateTimeOffset.UtcNow,
            resolves ? Change.Resolve : Change.Reply, occurredAt, cancellationToken);
    }

    private async Task<string> ProgressPublishedAsync(string deliveryId, JsonElement data, CancellationToken cancellationToken)
    {
        var ticketId = await TicketForRequestAsync(data, cancellationToken);
        if (ticketId is null) return "ignored";
        var summary = Clean(Text(data, "publicSummary"));
        var nextStep = Clean(Text(data, "nextStep"));
        var body = Clean(string.Join("\n\n", new[] { summary, nextStep is null ? null : $"Next step: {nextStep}" }.Where(x => x is not null)));
        if (body is null) return "ignored";
        return await AddSupportMessageAsync(ticketId.Value, $"progress:{deliveryId}", body, DateTimeOffset.UtcNow, Change.Update, null, cancellationToken);
    }

    private enum Change { Reply, Update, Resolve }

    private async Task<string> AddSupportMessageAsync(
        Guid ticketId, string tandemKey, string? body, DateTimeOffset createdAt, Change change, DateTimeOffset? statusAt, CancellationToken cancellationToken)
    {
        // The customer may reply at the same moment, which changes the ticket's revision under us.
        for (var attempt = 0; ; attempt++)
        {
            db.ChangeTracker.Clear();
            var ticket = await db.SupportTickets.SingleOrDefaultAsync(x => x.Id == ticketId, cancellationToken);
            if (ticket is null) return "ignored";
            if (statusAt is not null && ticket.TandemStatusAt >= statusAt) return "stale";
            if (body is not null && await db.SupportTicketMessages.AnyAsync(x => x.TandemMessageId == tandemKey, cancellationToken))
                return "duplicate";

            var now = DateTimeOffset.UtcNow;
            SupportTicketMessage? message = null;
            if (body is not null)
            {
                message = new SupportTicketMessage
                {
                    TicketId = ticket.Id, AuthorUserId = Guid.Empty, IsAdmin = true, Body = body,
                    TandemMessageId = tandemKey, CreatedAt = createdAt
                };
                db.SupportTicketMessages.Add(message);
            }
            var wasResolved = ticket.Status == SupportTicketStatuses.Resolved;
            if (change == Change.Resolve) ticket.Status = SupportTicketStatuses.Resolved;
            // A reply reopens a resolved ticket, as an admin reply does. A resolved account-closure request
            // stays resolved: the customer may already have a newer open one, and only one may be open.
            else if (change == Change.Reply && !(wasResolved && ticket.Kind == SupportTicketKinds.AccountClosure))
                ticket.Status = SupportTicketStatuses.AwaitingUser;
            if (statusAt is not null) ticket.TandemStatusAt = statusAt;
            ticket.Revision = Guid.NewGuid();

            if (change == Change.Resolve && !wasResolved)
                await NotifyAsync(ticket, $"support-status:{tandemKey}", "support.status", "Support ticket updated",
                    "Your support ticket was marked resolved. You can reply to reopen it if you still need help.", now, cancellationToken);
            else if (message is not null && change == Change.Update)
                await NotifyAsync(ticket, $"support-update:{tandemKey}", "support.status", "Support ticket updated",
                    "There is an update on your support ticket. Open the app to read it.", now, cancellationToken);
            else if (message is not null)
                await NotifyAsync(ticket, $"support-reply:{tandemKey}", "support.reply", "Support has replied",
                    "There is a new reply to your support ticket. Open the app to read it.", now, cancellationToken);

            try
            {
                // Message, status and notification commit together.
                await db.SaveChangesAsync(cancellationToken);
                return "applied";
            }
            catch (DbUpdateConcurrencyException) when (attempt < 3) { }
            catch (DbUpdateException) when (attempt < 3)
            {
                // Most likely the same delivery handled twice at once; the next pass sees the stored message.
                logger.LogInformation("Tandem event {Key} for ticket {TicketId} collided with another save; checking again.", tandemKey, ticketId);
            }
        }
    }

    private Task NotifyAsync(SupportTicket ticket, string eventId, string eventType, string title, string body, DateTimeOffset now, CancellationToken cancellationToken) =>
        outbox.EnqueueAsync(ticket.CompanyInstallationId, ticket.UserId, eventId, eventType,
            new UserPushMessage(title, body, $"/support/{ticket.Id}", new Dictionary<string, string> { ["ticketId"] = ticket.Id.ToString() }),
            now, cancellationToken);

    /// <summary>
    /// Finds the ticket a Tandem thread belongs to. Tandem replies carry no end-user details, so the
    /// only link is the thread: walk up from the parent until a message this app knows.
    /// </summary>
    private async Task<Guid?> TicketForThreadAsync(string parentId, CancellationToken cancellationToken)
    {
        var current = parentId;
        for (var depth = 0; depth < MaxThreadDepth && current is not null; depth++)
        {
            var id = current;
            var ticketId = await db.SupportTickets.Where(x => x.TandemMessageId == id).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(cancellationToken)
                ?? await db.SupportTicketMessages.Where(x => x.TandemMessageId == id).Select(x => (Guid?)x.TicketId).FirstOrDefaultAsync(cancellationToken);
            if (ticketId is not null) return ticketId;
            // A reply to a Tandem message this app has not stored (its webhook may still be on the way).
            current = (await tandem.GetMessageAsync(id, cancellationToken))?.ParentMessageId;
        }
        return null;
    }

    private async Task<Guid?> TicketForRequestAsync(JsonElement data, CancellationToken cancellationToken)
    {
        var submissionId = Text(data, "submissionId");
        var messageId = Text(data, "messageId");
        if (submissionId is not null &&
            await db.SupportTickets.Where(x => x.TandemSubmissionId == submissionId).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(cancellationToken) is { } bySubmission)
            return bySubmission;
        return messageId is null ? null
            : await db.SupportTickets.Where(x => x.TandemMessageId == messageId).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(cancellationToken);
    }

    // The app cannot open Tandem attachments yet, so the customer is at least told one was sent.
    private static string? WithAttachmentNotes(string? body, JsonElement message)
    {
        var parts = new List<string>();
        if (Clean(body) is { } text) parts.Add(text);
        if (message.TryGetProperty("attachments", out var attachments) && attachments.ValueKind == JsonValueKind.Array)
            foreach (var attachment in attachments.EnumerateArray())
                if (Text(attachment, "name") is { } name)
                    parts.Add($"[Attachment: {name} - files cannot be opened in the app yet. Reply here if you need it another way.]");
        return Clean(string.Join("\n\n", parts));
    }

    private static string? Clean(string? value)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        return text.Length <= MaxBody ? text : text[..(MaxBody - 1)] + "…";
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
