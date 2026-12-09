#nullable enable
namespace NeoBanking.Domain.Entities;

public sealed class SupportTicket : CompanyScopedEntity
{
    public Guid UserId { get; set; }
    public ApplicationUser? User { get; set; }
    public string Subject { get; set; } = string.Empty;
    public string Status { get; set; } = SupportTicketStatuses.AwaitingSupport;
    public Guid Revision { get; set; } = Guid.NewGuid();
    /// <summary>Optional ticket type, e.g. <see cref="SupportTicketKinds.AccountClosure"/>. Null for ordinary tickets.</summary>
    public string? Kind { get; set; }
    /// <summary>Tandem ticket submission id, set once the ticket has been sent to Tandem.</summary>
    public string? TandemSubmissionId { get; set; }
    /// <summary>Tandem message that opens the ticket's thread; replies in both directions hang under it.</summary>
    public string? TandemMessageId { get; set; }
    /// <summary>When the last applied Tandem status event occurred, so late deliveries of older events are ignored.</summary>
    public DateTimeOffset? TandemStatusAt { get; set; }
    public ICollection<SupportTicketMessage> Messages { get; set; } = new List<SupportTicketMessage>();
}

public sealed class SupportTicketMessage : AuditableEntity
{
    public Guid TicketId { get; set; }
    public SupportTicket? Ticket { get; set; }
    public Guid AuthorUserId { get; set; }
    public bool IsAdmin { get; set; }
    public string Body { get; set; } = string.Empty;
    /// <summary>
    /// Tandem message id once sent, or the id of the Tandem message or event this row was created from.
    /// Unique, so a webhook delivered twice adds one message.
    /// </summary>
    public string? TandemMessageId { get; set; }
    /// <summary>Null when the message is not for Tandem (bridge off, or it came from Tandem).</summary>
    public string? TandemSyncStatus { get; set; }
    public int TandemAttemptCount { get; set; }
    public DateTimeOffset? TandemNextAttemptAt { get; set; }
    public string? TandemError { get; set; }
}

public static class TandemSyncStatuses
{
    public const string Pending = "pending";
    public const string Sent = "sent";
    public const string Failed = "failed";
}

public static class SupportTicketKinds
{
    public const string AccountClosure = "account_closure";
}

public static class SupportTicketStatuses
{
    public const string AwaitingSupport = "awaiting_support";
    public const string AwaitingUser = "awaiting_user";
    public const string Resolved = "resolved";
    public static bool IsValid(string? status) => status is AwaitingSupport or AwaitingUser or Resolved;
}
