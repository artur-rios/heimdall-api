using ArturRios.Heimdall.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ArturRios.Heimdall.Data.EntityMaps;

internal static class WaitingListEntryDbMap
{
    public static void Configure(this EntityTypeBuilder<WaitingListEntry> entry)
    {
        entry.ToTable("waiting_list_entry");

        // Internal bigint Id as the key. The holder's reference is the mailed token; a System Admin's is
        // PublicId (FR-WL-06, FR-WL-07; §4.0).
        entry.HasKey(x => x.Id);

        entry.Property(x => x.PublicId).IsRequired();
        entry.HasIndex(x => x.PublicId).IsUnique();

        entry.Property(x => x.Email).IsRequired().HasMaxLength(256);
        entry.Property(x => x.ConfirmationTokenHash).IsRequired().HasMaxLength(64);
        entry.HasIndex(x => x.ConfirmationTokenHash).IsUnique();
        entry.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
        entry.Property(x => x.LastEmailSentAt).IsRequired();
        entry.Property(x => x.PrivacyNoticeVersion).IsRequired().HasMaxLength(50);

        // One entry per address without regard to case (FR-WL-01): a unique index over lower(email), named
        // ux_waiting_list_entry_email. EF models no expression index, so the AddWaitingList migration creates it
        // in raw SQL (the PersonDbMap precedent).
    }
}
