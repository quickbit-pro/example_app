#nullable enable

namespace NeoBanking.Domain.Entities;

/// <summary>
/// A mailbox provider refused at sign-up, copied from the platform's own blocklist.
/// The platform is the only author: rows here are replaced by each sync, never edited.
/// </summary>
public sealed class BlockedEmailDomain
{
    public string Domain { get; set; } = string.Empty;

    public DateTimeOffset SyncedAt { get; set; }
}
