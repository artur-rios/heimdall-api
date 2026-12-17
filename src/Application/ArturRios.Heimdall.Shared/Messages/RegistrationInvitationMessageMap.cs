using ArturRios.Util.Http;

namespace ArturRios.Heimdall.Shared.Messages;

/// <summary>
///     Status codes for Heimdall's registration mode (UC-63) and the registration invitation endpoints
///     (UC-64…UC-67), following their flows.
/// </summary>
public static class RegistrationInvitationMessageMap
{
    public static readonly IReadOnlyDictionary<string, int> StatusCodes =
        DataAccessMessageMap.CombinedWith(new Dictionary<string, int>
        {
            // UC-63 main flow, AF-63a and AF-63b.
            [RegistrationInvitationMessages.HeimdallRegistrationModeUpdated] = HttpStatusCodes.Ok,
            [ScopeMessages.RegistrationModeRequired] = HttpStatusCodes.BadRequest,
            [RegistrationInvitationMessages.HeimdallModeNotAllowed] = HttpStatusCodes.BadRequest,
            // UC-64 (FR-RI-12): the request's bounds, the target's mode, and the per-address answer.
            [RegistrationInvitationMessages.EmailsRequired] = HttpStatusCodes.BadRequest,
            [RegistrationInvitationMessages.TooManyEmails] = HttpStatusCodes.BadRequest,
            [RegistrationInvitationMessages.LifetimeOutOfRange] = HttpStatusCodes.BadRequest,
            [RegistrationInvitationMessages.KindRequired] = HttpStatusCodes.BadRequest,
            [RegistrationInvitationMessages.KindNotAllowed] = HttpStatusCodes.BadRequest,
            // FR-RI-27 (AF-64t, AF-64u): an unknown delivery, or a person asking for the codes.
            [RegistrationInvitationMessages.DeliveryUnknown] = HttpStatusCodes.BadRequest,
            [RegistrationInvitationMessages.CallerDeliveryForApplicationsOnly] = HttpStatusCodes.BadRequest,
            [RegistrationInvitationMessages.ComplimentaryNotAllowed] = HttpStatusCodes.BadRequest,
            [RegistrationInvitationMessages.PlanUnknown] = HttpStatusCodes.BadRequest,
            [RegistrationInvitationMessages.ComplimentaryUntilInPast] = HttpStatusCodes.BadRequest,
            [RegistrationInvitationMessages.InvitationsNotAccepted] = HttpStatusCodes.Conflict,
            // FR-AP-18: an application's token no longer honoured (UC-57's answer), or honoured but not here.
            [ApplicationTokenMessages.TokenNotAccepted] = HttpStatusCodes.Unauthorized,
            [RegistrationInvitationMessages.ApplicationMayNotInvite] = HttpStatusCodes.Forbidden,
            [RegistrationInvitationMessages.InvitationsProcessed] = HttpStatusCodes.Ok,
            // UC-66: revoking, and the three states an invitation cannot be revoked from.
            [RegistrationInvitationMessages.InvitationNotFound] = HttpStatusCodes.NotFound,
            [RegistrationInvitationMessages.InvitationAlreadyUsed] = HttpStatusCodes.Conflict,
            [RegistrationInvitationMessages.InvitationAlreadyRevoked] = HttpStatusCodes.Conflict,
            [RegistrationInvitationMessages.InvitationAlreadyExpired] = HttpStatusCodes.Conflict,
            [RegistrationInvitationMessages.InvitationRevoked] = HttpStatusCodes.Ok,
            // A scope's invitations: the scope is unknown or logically deleted, or the actor is not an owner.
            [ScopeMessages.ScopeNotFound] = HttpStatusCodes.NotFound,
            [ScopeMessages.NotScopeOwner] = HttpStatusCodes.Forbidden,
            // A suspended account's scope refuses its owners, but the holder reading or deleting (FR-BI-20..24).
            [CustomerAccountMessages.AccountSuspended] = BillingStatusCodes.PaymentRequired
        });
}
