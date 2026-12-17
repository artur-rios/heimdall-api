using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ArturRios.Heimdall.Data.EntityMaps;

internal static class RegistrationInvitationDbMap
{
    public static void Configure(this EntityTypeBuilder<RegistrationInvitation> invitation)
    {
        // At most five wrong-address attempts are charged (FR-RI-11), and an invitation ends at most once:
        // used or revoked, never both (§4.11).
        invitation.ToTable("registration_invitation", table =>
        {
            table.HasCheckConstraint("ck_registration_invitation_attempts", "failed_attempts BETWEEN 0 AND 5");
            table.HasCheckConstraint("ck_registration_invitation_one_end", "used_at IS NULL OR revoked_at IS NULL");
            // A scope's invitation is ScopeUser and a Heimdall one never is; only a Customer invitation carries a
            // free plan, and its end only with it (FR-RI-25).
            table.HasCheckConstraint(
                "ck_registration_invitation_kind_matches_target", "(scope_id IS NOT NULL) = (kind = 2)");
            table.HasCheckConstraint("ck_registration_invitation_kind_known", "kind BETWEEN 0 AND 2");
            table.HasCheckConstraint(
                "ck_registration_invitation_complimentary_customer_only",
                "(complimentary_plan_id IS NULL AND complimentary_until IS NULL) OR " +
                "(kind = 1 AND complimentary_plan_id IS NOT NULL)");
            // A person or an application sends it, never both (FR-RI-26).
            table.HasCheckConstraint(
                "ck_registration_invitation_one_sender",
                "invited_by_person_id IS NULL OR invited_by_application_id IS NULL");
        });

        // Internal bigint Id as the key. The registrant's reference is the mailed code; the target's owners'
        // is PublicId (FR-RI-16, FR-RI-17; §4.0).
        invitation.HasKey(x => x.Id);

        invitation.Property(x => x.PublicId).IsRequired();
        invitation.HasIndex(x => x.PublicId).IsUnique();

        invitation.Property(x => x.Email).IsRequired().HasMaxLength(256);
        invitation.Property(x => x.CodeHash).IsRequired();
        invitation.HasIndex(x => x.CodeHash).IsUnique();
        invitation.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
        invitation.Property(x => x.ExpiresAt).IsRequired();
        invitation.Property(x => x.FailedAttempts).HasDefaultValue(0);
        invitation.Property(x => x.Delivery).HasDefaultValue(RegistrationInvitationDeliveries.Email);

        // At most one open invitation per target and address (FR-RI-08): a partial unique index over
        // (COALESCE(scope_id, 0), lower(email)) WHERE used_at IS NULL AND revoked_at IS NULL, named
        // ux_registration_invitation_open_address. COALESCE makes Heimdall (a null scope) one target, which a
        // plain index would not, since nulls never collide; lower() matches how every address is compared.
        // EF models neither an expression index nor COALESCE, so it is created in raw SQL by the
        // AddRegistrationInvitations migration and not mapped here (the PersonDbMap precedent). The predicate
        // reads only "neither used nor revoked": an index cannot read now(), so an expired or exhausted row
        // keeps the slot until a new invitation to the address revokes it.

        // An invitation means nothing once its scope is gone (UC-05).
        invitation.HasOne(x => x.Scope)
            .WithMany()
            .HasForeignKey(x => x.ScopeId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.Cascade);

        invitation.HasOne(x => x.ComplimentaryPlan)
            .WithMany()
            .HasForeignKey(x => x.ComplimentaryPlanId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.Restrict);

        // The sender's removal does not end it: the invitation stands for the target, not for them.
        invitation.HasOne(x => x.InvitedBy)
            .WithMany()
            .HasForeignKey(x => x.InvitedByPersonId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.SetNull);

        // Nor does the sending application's: its invitations keep working after it is deleted, as a removed
        // person's do. The application's list (UC-65) filters on this column.
        invitation.HasOne(x => x.InvitedByApplication)
            .WithMany()
            .HasForeignKey(x => x.InvitedByApplicationId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.SetNull);
    }
}
