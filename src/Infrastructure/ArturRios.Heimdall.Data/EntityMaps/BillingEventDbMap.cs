using ArturRios.Heimdall.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ArturRios.Heimdall.Data.EntityMaps;

internal static class BillingEventDbMap
{
    public static void Configure(this EntityTypeBuilder<BillingEvent> billingEvent)
    {
        billingEvent.ToTable("billing_event");

        billingEvent.HasKey(x => x.Id);

        billingEvent.Property(x => x.Provider).IsRequired().HasMaxLength(32);
        billingEvent.Property(x => x.ProviderEventId).IsRequired().HasMaxLength(128);
        billingEvent.Property(x => x.EventType).IsRequired().HasMaxLength(64);
        billingEvent.Property(x => x.Applied).HasDefaultValue(false);

        // An event is recorded once per provider; a redelivery meets this index.
        billingEvent.HasIndex(x => new { x.Provider, x.ProviderEventId }).IsUnique();

        // The retention pass finds old rows by when they arrived.
        billingEvent.HasIndex(x => x.ReceivedAt);

        // The account's deletion keeps the event, without the account.
        billingEvent.HasOne<CustomerAccount>()
            .WithMany()
            .HasForeignKey(x => x.CustomerAccountId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.SetNull);
    }
}
