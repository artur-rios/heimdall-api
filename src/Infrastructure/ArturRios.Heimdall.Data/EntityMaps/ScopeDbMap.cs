using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ArturRios.Heimdall.Data.EntityMaps;

internal static class ScopeDbMap
{
    public static void Configure(this EntityTypeBuilder<Scope> scope)
    {
        // A mode is one of the four (FR-RI-01), and Google sign-in needs registration open in some way
        // (FR-RI-03): a Closed scope with Google on would let Google sign-up past the closed door.
        scope.ToTable("scope", table =>
        {
            table.HasCheckConstraint("ck_scope_registration_mode_known", "registration_mode BETWEEN 0 AND 3");
            table.HasCheckConstraint(
                "ck_scope_google_requires_open_registration", "NOT google_sign_in_enabled OR registration_mode <> 0");
        });

        scope.HasKey(x => x.Id);

        scope.Property(x => x.PublicId).IsRequired();
        scope.HasIndex(x => x.PublicId).IsUnique();

        scope.Property(x => x.Name).IsRequired();

        // A name is unique without regard to case within its paying account, and among unbilled scopes
        // (FR-BI-04, AF-01a / AF-03b): two partial unique indexes over lower(name), ux_scope_billed_name on
        // (customer_account_id, lower(name)) and ux_scope_unbilled_name on lower(name). EF models no expression
        // index, so the AddCustomerAccounts migration creates them in raw SQL (the PersonDbMap precedent).

        // An account is never deleted while a scope, live or logically deleted, still names it.
        scope.HasOne(x => x.CustomerAccount)
            .WithMany()
            .HasForeignKey(x => x.CustomerAccountId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.Restrict);

        scope.Property(x => x.IsDeleted).HasDefaultValue(false);
        scope.Property(x => x.GoogleSignInEnabled).HasDefaultValue(false);
        scope.Property(x => x.RegistrationMode).HasDefaultValue(RegistrationModes.Closed);

        scope.Property(x => x.DefaultLegalBasis);
        scope.Property(x => x.PrivacyNoticeUri);

        scope.Property(x => x.EmailVerificationUrl);
        scope.Property(x => x.PasswordResetUrl);
        scope.Property(x => x.RegistrationInvitationUrl);
        scope.Property(x => x.EmailSenderAddress);
        scope.Property(x => x.EmailSenderName);

        scope.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
        scope.Property(x => x.UpdatedAt).HasDefaultValueSql("now()");

        // Relationships to Application, GoogleUser, ScopeOwner and ScopeUser are configured from
        // their respective dependent-side maps.
    }
}
