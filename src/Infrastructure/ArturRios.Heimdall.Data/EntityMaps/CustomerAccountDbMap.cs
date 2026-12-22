using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ArturRios.Heimdall.Data.EntityMaps;

internal static class CustomerAccountDbMap
{
    public static void Configure(this EntityTypeBuilder<CustomerAccount> account)
    {
        account.ToTable("customer_account", table =>
        {
            table.HasCheckConstraint("ck_customer_account_status_known", "status BETWEEN 0 AND 3");
            table.HasCheckConstraint("ck_customer_account_billing_cycle_known",
                "billing_cycle IS NULL OR billing_cycle BETWEEN 0 AND 1");
            table.HasCheckConstraint("ck_customer_account_lapse_cause_known",
                "lapse_cause IS NULL OR lapse_cause BETWEEN 0 AND 2");
        });

        account.HasKey(x => x.Id);

        account.Property(x => x.PublicId).IsRequired();
        account.HasIndex(x => x.PublicId).IsUnique();

        account.Property(x => x.Status).HasDefaultValue(CustomerAccountStatuses.NoPlan);
        account.Property(x => x.IsComplimentary).HasDefaultValue(false);
        account.Property(x => x.CancelsAtPeriodEnd).HasDefaultValue(false);
        account.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
        account.Property(x => x.UpdatedAt).HasDefaultValueSql("now()");

        account.Property(x => x.BillingCustomerId).HasMaxLength(64);
        account.Property(x => x.BillingSubscriptionId).HasMaxLength(64);
        account.Property(x => x.PendingCheckoutId).HasMaxLength(64);
        account.Property(x => x.PendingCheckoutProvider).HasMaxLength(32);
        account.Property(x => x.BillingProvider).HasMaxLength(32);

        // The pass finds the accounts whose grace ended or whose deletion is due.
        account.HasIndex(x => x.GraceEndsAt).HasFilter("grace_ends_at IS NOT NULL");
        account.HasIndex(x => x.DeletionDueAt).HasFilter("deletion_due_at IS NOT NULL");

        // A provider's subscription pays for one account (stage 2b).
        account.HasIndex(x => x.BillingSubscriptionId)
            .IsUnique()
            .HasDatabaseName("ux_customer_account_billing_subscription_id")
            .HasFilter("billing_subscription_id IS NOT NULL");

        // One account per person; a holderless account (null) is not a person's (FR-BI-02, FR-BI-07).
        account.HasIndex(x => x.PersonId).IsUnique().HasFilter("person_id IS NOT NULL");

        // The holder's deletion leaves the account holderless while a scope still names it; the deletion path
        // removes it otherwise (FR-BI-07).
        account.HasOne(x => x.Person)
            .WithOne(x => x.CustomerAccount)
            .HasForeignKey<CustomerAccount>(x => x.PersonId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.SetNull);

        account.HasOne(x => x.Plan)
            .WithMany()
            .HasForeignKey(x => x.PlanId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
