using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Mediator.Query;

namespace ArturRios.Heimdall.Query.Output;

/// <summary>
///     One registration invitation as its target's owners list it (UC-65, FR-RI-16): what they need to recognise
///     it and revoke it.
/// </summary>
/// <remarks>Deliberately without the code and its digest, which exist nowhere an API answer can reach (FR-RI-09).</remarks>
public class RegistrationInvitationOutput : QueryOutput
{
    /// <summary>The invitation's public id, which UC-66 revokes it by.</summary>
    public Guid Id { get; init; }

    /// <summary>What its code registers (FR-RI-25).</summary>
    public RegistrationInvitationKinds Kind { get; init; }

    /// <summary>A customer invitation's free plan code, if it carries one.</summary>
    public string? ComplimentaryPlan { get; init; }

    /// <summary>When that free plan ends, if it does.</summary>
    public DateTime? ComplimentaryUntil { get; init; }

    /// <summary>The address it was sent to.</summary>
    public string Email { get; init; } = string.Empty;

    /// <summary>The first that applies of <c>Used</c>, <c>Exhausted</c>, <c>Expired</c>, <c>Revoked</c> and <c>Pending</c>.</summary>
    public RegistrationInvitationStatuses Status { get; init; }

    public DateTime CreatedAt { get; init; }

    public DateTime ExpiresAt { get; init; }

    /// <summary>When its code registered an identity, if it did.</summary>
    public DateTime? UsedAt { get; init; }

    /// <summary>When it was revoked, if it was.</summary>
    public DateTime? RevokedAt { get; init; }

    /// <summary>Who sent it; <c>null</c> once that person is removed or anonymised.</summary>
    public Guid? InvitedById { get; init; }

    /// <summary>The sender's name, under the same condition as <see cref="InvitedById" />.</summary>
    public string? InvitedByName { get; init; }

    /// <summary>
    ///     The application that sent it with its own token (FR-RI-26), while the application exists; <c>null</c> when a
    ///     person sent it. Never set with <see cref="InvitedById" />.
    /// </summary>
    public Guid? InvitedByApplicationId { get; init; }

    /// <summary>That application's name; <c>null</c> when <see cref="InvitedByApplicationId" /> is.</summary>
    public string? InvitedByApplicationName { get; init; }

    /// <summary>How its code reached the invitee (FR-RI-27): mailed by Heimdall, or given to the application.</summary>
    public RegistrationInvitationDeliveries Delivery { get; init; }
}
