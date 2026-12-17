using System.ComponentModel.DataAnnotations;
using System.Linq.Expressions;
using ArturRios.Data.Relational.Core.Entities;
using ArturRios.Heimdall.Domain.Enums;

namespace ArturRios.Heimdall.Domain.Entities;

/// <summary>
///     An invitation to register (FR-RI-08 to FR-RI-17): a code emailed to one address that registers one
///     identity in one target — a <c>User</c> of <see cref="Scope" />, or a <c>SystemAdmin</c> or customer when
///     <see cref="ScopeId" /> is <c>null</c> (Heimdall), as its <see cref="Kind" /> says. It ends at most once, used or revoked, and stops
///     working when it expires or five wrong-address attempts have been charged to it.
/// </summary>
/// <remarks>
///     At most one row per target and lower-cased address is neither used nor revoked, which a partial unique
///     index holds. An expired or exhausted row still counts until something closes it, so sending to the
///     address again revokes it in the same write that inserts the new one. <see cref="UsedAt" />,
///     <see cref="RevokedAt" /> and <see cref="FailedAttempts" /> are written only by conditional writes that
///     require the row to be open (NFR-27), never by a whole-row save.
/// </remarks>
public class RegistrationInvitation : Entity<long>
{
    /// <summary>Wrong-address attempts after which the invitation is exhausted (FR-RI-11).</summary>
    public const int MaxFailedAttempts = 5;

    /// <summary>
    ///     How the target's owners list and revoke it (FR-RI-16, FR-RI-17). Random, so it discloses nothing
    ///     about the invitee.
    /// </summary>
    public Guid PublicId { get; init; } = Guid.NewGuid();

    /// <summary>Foreign key to the target scope (internal Id), or <c>null</c> for a Heimdall invitation.</summary>
    public long? ScopeId { get; init; }

    /// <summary>
    ///     What the code registers (FR-RI-25): <c>ScopeUser</c> exactly when <see cref="ScopeId" /> is set, and
    ///     <c>SystemAdmin</c> or <c>Customer</c> for Heimdall.
    /// </summary>
    public RegistrationInvitationKinds Kind { get; init; }

    /// <summary>The free plan a <c>Customer</c> invitation starts the account on; <c>null</c> otherwise.</summary>
    public long? ComplimentaryPlanId { get; init; }

    /// <summary>When that free plan ends; <c>null</c> for none.</summary>
    public DateTime? ComplimentaryUntil { get; init; }

    public Plan? ComplimentaryPlan { get; init; }

    /// <summary>The invited address, trimmed; the code works only with it (FR-RI-08).</summary>
    [MaxLength(256)]
    public string Email { get; init; } = string.Empty;

    /// <summary>
    ///     SHA-256 of the code's canonical form, as lowercase hex, through <c>SingleUseTokenHash</c>
    ///     (FR-RI-09). The code itself exists only in the invitation email.
    /// </summary>
    [MaxLength(64)]
    public string CodeHash { get; init; } = string.Empty;

    /// <summary>
    ///     Foreign key to the administrator who sent it (internal Id). Cleared when they are anonymised, and
    ///     set to null by the database when they are hard-deleted.
    /// </summary>
    public long? InvitedByPersonId { get; set; }

    /// <summary>
    ///     Foreign key to the application that sent it with its own token (internal Id, FR-RI-26); <c>null</c> when a
    ///     person sent it. Never set with <see cref="InvitedByPersonId" />. Set to null by the database when the
    ///     application is hard-deleted: the invitation stands.
    /// </summary>
    public long? InvitedByApplicationId { get; init; }

    public DateTime CreatedAt { get; init; }

    /// <summary>When it stops working: <see cref="CreatedAt" /> plus the lifetime chosen at send (FR-RI-12).</summary>
    public DateTime ExpiresAt { get; init; }

    /// <summary>When its code registered an identity; <c>null</c> until then (FR-RI-10).</summary>
    public DateTime? UsedAt { get; set; }

    /// <summary>When it was revoked (FR-RI-17), or closed by a newer invitation (FR-RI-08); never set with <see cref="UsedAt" />.</summary>
    public DateTime? RevokedAt { get; set; }

    /// <summary>Wrong-address attempts charged to it, 0 to <see cref="MaxFailedAttempts" /> (FR-RI-11).</summary>
    public int FailedAttempts { get; set; }

    /// <summary>How its code reached the invitee (FR-RI-27): mailed, or given to the application that sent it.</summary>
    public RegistrationInvitationDeliveries Delivery { get; init; }

    /// <summary>The person its code created, for the list; <c>null</c> otherwise.</summary>
    public Guid? RegisteredPersonPublicId { get; set; }

    /// <summary>The Google User its code created, for the list; <c>null</c> otherwise.</summary>
    public Guid? RegisteredGoogleUserPublicId { get; set; }

    public Scope? Scope { get; init; }

    public Person? InvitedBy { get; init; }

    public Application? InvitedByApplication { get; init; }

    /// <summary>
    ///     Open at <paramref name="now" /> (FR-RI-10): neither used nor revoked, its expiry still ahead, and
    ///     short of <see cref="MaxFailedAttempts" /> wrong-address attempts. An expression, so a query and a
    ///     conditional write ask exactly the same question.
    /// </summary>
    public static Expression<Func<RegistrationInvitation, bool>> OpenAt(DateTime now) =>
        invitation => invitation.UsedAt == null && invitation.RevokedAt == null && invitation.ExpiresAt > now &&
                      invitation.FailedAttempts < MaxFailedAttempts;

    /// <summary>
    ///     The invitations whose <see cref="StatusAt" /> is <paramref name="status" /> at <paramref name="now" />,
    ///     as one expression a query can translate to SQL, so a filtered page is cut after the filter rather than
    ///     before it. It follows <see cref="StatusAt" />'s precedence exactly.
    /// </summary>
    public static Expression<Func<RegistrationInvitation, bool>> WithStatusAt(
        RegistrationInvitationStatuses status, DateTime now) =>
        status switch
        {
            RegistrationInvitationStatuses.Used => x => x.UsedAt != null,
            RegistrationInvitationStatuses.Exhausted => x => x.UsedAt == null && x.FailedAttempts >= MaxFailedAttempts,
            RegistrationInvitationStatuses.Expired => x =>
                x.UsedAt == null && x.FailedAttempts < MaxFailedAttempts && x.ExpiresAt <= (x.RevokedAt ?? now),
            RegistrationInvitationStatuses.Revoked => x =>
                x.UsedAt == null && x.FailedAttempts < MaxFailedAttempts && x.RevokedAt != null &&
                x.ExpiresAt > x.RevokedAt,
            _ => x => x.UsedAt == null && x.FailedAttempts < MaxFailedAttempts && x.RevokedAt == null &&
                      x.ExpiresAt > now
        };

    /// <summary>
    ///     The status it is listed with at <paramref name="now" /> (FR-RI-16): the first that applies of
    ///     <c>Used</c>, <c>Exhausted</c>, <c>Expired</c> (its expiry no later than its revocation, or than
    ///     <paramref name="now" /> when it is not revoked), <c>Revoked</c> and <c>Pending</c>.
    /// </summary>
    public RegistrationInvitationStatuses StatusAt(DateTime now)
    {
        if (UsedAt is not null)
        {
            return RegistrationInvitationStatuses.Used;
        }

        if (FailedAttempts >= MaxFailedAttempts)
        {
            return RegistrationInvitationStatuses.Exhausted;
        }

        if (ExpiresAt <= (RevokedAt ?? now))
        {
            return RegistrationInvitationStatuses.Expired;
        }

        return RevokedAt is not null ? RegistrationInvitationStatuses.Revoked : RegistrationInvitationStatuses.Pending;
    }
}
