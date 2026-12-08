using ArturRios.Heimdall.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ArturRios.Heimdall.Data.EntityMaps;

internal static class CustomerNoticeDbMap
{
    public static void Configure(this EntityTypeBuilder<CustomerNotice> notice)
    {
        notice.ToTable("customer_notice", table =>
            table.HasCheckConstraint("ck_customer_notice_kind_known", "kind BETWEEN 0 AND 7"));

        notice.HasKey(x => x.Id);

        // A notice is recorded once per account, kind and cycle; a second run meets this index.
        notice.HasIndex(x => new { x.CustomerAccountId, x.Kind, x.CycleKey }).IsUnique();

        // The notice lives as long as its account.
        notice.HasOne<CustomerAccount>()
            .WithMany()
            .HasForeignKey(x => x.CustomerAccountId)
            .IsRequired()
            .OnDelete(DeleteBehavior.Cascade);
    }
}
