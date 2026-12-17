namespace ArturRios.Heimdall.Shared.Messages;

/// <summary>
///     Messages of Heimdall's own registration mode (UC-63) and of registration invitations (UC-64…UC-69):
///     sending, listing, revoking and redeeming them. The scope's mode messages are <see cref="ScopeMessages" />'
///     and the registration answers <see cref="AuthMessages" />'.
/// </summary>
public static class RegistrationInvitationMessages
{
    /// <summary>AF-63b (FR-RI-06): an open mode for Heimdall, which would let anyone become a System Admin.</summary>
    public const string HeimdallModeNotAllowed = "Heimdall's registration can only be Closed or InviteOnly.";

    /// <summary>UC-63 success: Heimdall's registration mode was changed.</summary>
    public const string HeimdallRegistrationModeUpdated = "Heimdall's registration mode updated successfully.";

    /// <summary>UC-64 (FR-RI-12): no address to invite, after trimming and collapsing duplicates.</summary>
    public const string EmailsRequired = "At least one email address is required.";

    /// <summary>UC-64 (FR-RI-12): more addresses than one request may invite.</summary>
    public const string TooManyEmails = "At most 50 email addresses can be invited at once.";

    /// <summary>UC-64 (FR-RI-12): a lifetime outside 1 hour to 30 days, refused rather than clamped.</summary>
    public const string LifetimeOutOfRange = "An invitation must be valid for between 1 hour and 30 days.";

    // AF-64l to AF-64p (FR-RI-25): the kind and the free plan.
    public const string KindRequired = "Choose the invitation's kind: systemAdmin or customer.";
    public const string KindNotAllowed = "A scope's invitations have no kind to choose.";

    /// <summary>FR-RI-27: the send named a delivery other than <c>email</c> or <c>caller</c>.</summary>
    public const string DeliveryUnknown = "Delivery must be email or caller.";

    /// <summary>FR-RI-27 (AF-64t): a person asked for the codes; only an application acting with its own token may.</summary>
    public const string CallerDeliveryForApplicationsOnly = "Only an application may receive invitation codes.";
    public const string ComplimentaryNotAllowed = "Only a customer invitation can carry a free plan.";
    public const string PlanUnknown = "Choose a plan: starter, growth or scale.";
    public const string ComplimentaryUntilInPast = "The free plan must end in the future.";

    /// <summary>UC-64 (FR-RI-12): the target's mode does not accept invitations; nothing is sent.</summary>
    public const string InvitationsNotAccepted = "Registration here doesn't accept invitations.";

    /// <summary>UC-64 success: every address has its own outcome in the answer.</summary>
    public const string InvitationsProcessed = "Invitations processed.";

    /// <summary>UC-66: no invitation of this target with that identifier.</summary>
    public const string InvitationNotFound = "Invitation not found.";

    /// <summary>UC-66: the invitation was already redeemed.</summary>
    public const string InvitationAlreadyUsed = "This invitation was already used.";

    /// <summary>UC-66: the invitation was already revoked.</summary>
    public const string InvitationAlreadyRevoked = "This invitation was already revoked.";

    /// <summary>UC-66: the invitation has already expired, or has spent its wrong-address attempts.</summary>
    public const string InvitationAlreadyExpired = "This invitation has already expired.";

    /// <summary>UC-66 success.</summary>
    public const string InvitationRevoked = "Invitation revoked.";

    /// <summary>
    ///     FR-AP-18: an application's token is honoured, but not for this scope's invitations — it is another scope's
    ///     application, or no owner has allowed it (UC-83).
    /// </summary>
    public const string ApplicationMayNotInvite = "This application may not manage this scope's registration invitations.";
}
