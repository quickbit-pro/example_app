using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using NeoBanking.Domain.Entities;

namespace NeoBanking.Infrastructure.Persistence.Configurations;

public sealed class SupportTicketConfiguration : IEntityTypeConfiguration<SupportTicket>
{
    public void Configure(EntityTypeBuilder<SupportTicket> builder)
    {
        builder.ToTable("support_tickets");
        builder.ConfigureCompanyScopedEntity();
        builder.Property(x => x.Subject).IsRequired().HasMaxLength(160);
        builder.Property(x => x.Status).IsRequired().HasMaxLength(24);
        builder.Property(x => x.Revision).IsConcurrencyToken();
        builder.Property(x => x.Kind).HasMaxLength(32);
        builder.Property(x => x.TandemSubmissionId).HasMaxLength(200);
        builder.Property(x => x.TandemMessageId).HasMaxLength(200);
        builder.HasIndex(x => x.TandemSubmissionId);
        builder.HasIndex(x => x.TandemMessageId);
        builder.HasOne(x => x.CompanyInstallation).WithMany()
            .HasForeignKey(x => x.CompanyInstallationId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(x => x.User).WithMany()
            .HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(x => new { x.CompanyInstallationId, x.UserId, x.UpdatedAt });
        builder.HasIndex(x => new { x.CompanyInstallationId, x.Status, x.UpdatedAt });
        // One open account-closure request per member; support closing it frees the slot.
        builder.HasIndex(x => new { x.CompanyInstallationId, x.UserId }).IsUnique()
            .HasFilter("\"Kind\" = 'account_closure' AND \"Status\" <> 'resolved'");
    }
}

public sealed class SupportTicketMessageConfiguration : IEntityTypeConfiguration<SupportTicketMessage>
{
    public void Configure(EntityTypeBuilder<SupportTicketMessage> builder)
    {
        builder.ToTable("support_ticket_messages");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Body).IsRequired().HasMaxLength(8000);
        builder.HasOne(x => x.Ticket).WithMany(x => x.Messages)
            .HasForeignKey(x => x.TicketId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(x => new { x.TicketId, x.CreatedAt });
        builder.Property(x => x.TandemMessageId).HasMaxLength(200);
        builder.Property(x => x.TandemSyncStatus).HasMaxLength(16);
        builder.Property(x => x.TandemError).HasMaxLength(1000);
        builder.HasIndex(x => x.TandemMessageId).IsUnique();
        builder.HasIndex(x => new { x.TandemSyncStatus, x.TandemNextAttemptAt })
            .HasFilter("\"TandemSyncStatus\" = 'pending'");
    }
}
