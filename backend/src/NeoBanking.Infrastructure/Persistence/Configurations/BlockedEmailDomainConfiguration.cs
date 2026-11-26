#nullable enable

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using NeoBanking.Domain.Entities;

namespace NeoBanking.Infrastructure.Persistence.Configurations;

public sealed class BlockedEmailDomainConfiguration : IEntityTypeConfiguration<BlockedEmailDomain>
{
    public void Configure(EntityTypeBuilder<BlockedEmailDomain> builder)
    {
        builder.ToTable("blocked_email_domains");
        builder.HasKey(domain => domain.Domain);
        builder.Property(domain => domain.Domain).HasMaxLength(253);
    }
}
