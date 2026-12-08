using ArturRios.Util.Http;

namespace ArturRios.Heimdall.Shared.Messages;

/// <summary>
///     Maps each <see cref="AuthMessages" /> value to its HTTP status code, following the UC-11,
///     UC-12, UC-13, UC-14, UC-15, UC-25, UC-26, UC-47, UC-68 and UC-69 flows. Passed to the response resolver.
/// </summary>
public static class AuthMessageMap
{
    public static readonly IReadOnlyDictionary<string, int> StatusCodes =
        DataAccessMessageMap.CombinedWith(new Dictionary<string, int>
        {
            // UC-11 main flow — authenticated, token issued.
            [AuthMessages.LoginSuccessful] = HttpStatusCodes.Ok,
            // AF-11g — password check passed, a UC-38 challenge token was issued instead.
            [AuthMessages.TwoFactorRequired] = HttpStatusCodes.Ok,
            // UC-11 and UC-25 for a restricted identity (NFR-24) — a subject-rights-only token.
            [AuthMessages.SubjectRightsOnlySignIn] = HttpStatusCodes.Ok,
            // AF-11a…AF-11e — every rejection answers alike, so none of them is distinguishable.
            [AuthMessages.InvalidCredentials] = HttpStatusCodes.Unauthorized,
            // AF-11j and AF-25k (FR-BI-22) — the credential checked out, and the scope is billed to a
            // Suspended account. Says nothing of billing.
            [CustomerAccountMessages.AppUnavailable] = BillingStatusCodes.PaymentRequired,
            // AF-11f — malformed request. UC-12's validator reuses the two email messages.
            [AuthMessages.EmailRequired] = HttpStatusCodes.BadRequest,
            [AuthMessages.EmailInvalid] = HttpStatusCodes.BadRequest,
            [AuthMessages.PasswordRequired] = HttpStatusCodes.BadRequest,
            // UC-12 main flow and AF-12a — both answer 200 with the same message.
            [AuthMessages.PasswordRecoveryRequested] = HttpStatusCodes.Ok,
            // UC-13 main flow — the password was changed.
            [AuthMessages.PasswordResetSuccessful] = HttpStatusCodes.Ok,
            // UC-14 main flow — the address was confirmed.
            [AuthMessages.EmailVerifiedSuccessfully] = HttpStatusCodes.Ok,
            // UC-15 main flow — a fresh verification link was issued and mailed.
            [AuthMessages.VerificationEmailSent] = HttpStatusCodes.Ok,
            // AF-15a — the address is already verified, so no link is worth sending.
            [AuthMessages.EmailAlreadyVerified] = HttpStatusCodes.BadRequest,
            // AF-15b, AF-15c — the person's account-email budget refused the send (FR-PE-16): the
            // cooldown, or the day's limit. The status UC-51's AF-51e answers with.
            [AuthMessages.EmailSentRecently] = HttpStatusCodes.TooManyRequests,
            [AuthMessages.AccountEmailLimitReached] = HttpStatusCodes.TooManyRequests,
            // UC-15 — the caller's own token names a person who no longer exists (ClaimsOnly outlives a
            // hard deletion). The same answer UC-07 AF-07a gives for the same fact.
            [AuthMessages.PersonNotFound] = HttpStatusCodes.NotFound,
            // AF-13a…AF-13c, and AF-14a…AF-14c — each token rejection is named, and all of them are bad
            // requests. The two use cases specify the same three messages, so they share these entries.
            [AuthMessages.TokenInvalid] = HttpStatusCodes.BadRequest,
            [AuthMessages.TokenExpired] = HttpStatusCodes.BadRequest,
            [AuthMessages.TokenAlreadyUsed] = HttpStatusCodes.BadRequest,
            // AF-13d, and UC-14's input validation — malformed request. The password messages are shared
            // with AF-11f.
            [AuthMessages.TokenRequired] = HttpStatusCodes.BadRequest,
            [AuthMessages.PasswordTooShort] = HttpStatusCodes.BadRequest,
            // UC-25 main flow — the Google account was signed up or signed in and a token issued.
            [AuthMessages.GoogleSignInSuccessful] = HttpStatusCodes.Ok,
            // AF-25a and AF-25d — an unverifiable token and a deleted Google User answer alike, as
            // UC-11's rejections do. Shared with UC-26 AF-26a, whose refusals are the same fact.
            [AuthMessages.GoogleAuthenticationFailed] = HttpStatusCodes.Unauthorized,
            // UC-26 main flow — the Google session ended and the client should drop the token.
            [AuthMessages.GoogleSignOutSuccessful] = HttpStatusCodes.Ok,
            // AF-25b — the scope is missing, deleted, or has the setting off. 403 rather than 404: the
            // use case refuses the operation without saying which of the three is the reason.
            [AuthMessages.GoogleSignInUnavailable] = HttpStatusCodes.Forbidden,
            // AF-25f — a sign-up whose address Google does not vouch for. 403, as AF-25b: the caller
            // is who the token says, and is refused the operation.
            [AuthMessages.GoogleEmailNotVerified] = HttpStatusCodes.Forbidden,
            // AF-25c — the verified address is already taken within the scope.
            [AuthMessages.EmailAlreadyExists] = HttpStatusCodes.Conflict,
            // UC-47 main flow and AF-47b — queued, answered alike for every address.
            [AuthMessages.RegistrationRequested] = HttpStatusCodes.Accepted,
            // AF-47a — closed, missing and deleted scopes alike; says nothing about any address.
            [AuthMessages.RegistrationUnavailable] = HttpStatusCodes.Forbidden,
            // AF-47n / AF-68e — an invite-only scope and no code; says nothing about any address.
            [AuthMessages.RegistrationByInvitationOnly] = HttpStatusCodes.Forbidden,
            // AF-68b / AF-69b — every failure of an invitation code answers alike (FR-RI-20).
            [AuthMessages.InvitationCodeInvalid] = HttpStatusCodes.BadRequest,
            // AF-68c / AF-69c — the invited address is already held in the target; the code is not spent.
            [AuthMessages.AddressAlreadyRegistered] = HttpStatusCodes.Conflict,
            // UC-68 / UC-69 main flow — the identity exists, verified, and the code is spent.
            [AuthMessages.AccountCreated] = HttpStatusCodes.Created,
            // AF-69a — Heimdall is Closed.
            [AuthMessages.AdminRegistrationClosed] = HttpStatusCodes.Forbidden,
            [AuthMessages.ScopeNotAcceptingAccounts] = HttpStatusCodes.Forbidden,
            // UC-47 confirmation — the link is followed without the sign-up password; nothing was consumed.
            [AuthMessages.ConfirmationPasswordRequired] = HttpStatusCodes.UnprocessableEntity,
            // UC-47 confirmation — the password is not the one chosen at sign-up; nothing was consumed.
            [AuthMessages.ConfirmationPasswordIncorrect] = HttpStatusCodes.Unauthorized,
            // AF-47c — malformed request. Email and password messages share their text with the
            // AF-11f entries above; the name messages are UC-47's own.
            [AuthMessages.ScopeRequired] = HttpStatusCodes.BadRequest,
            [PersonMessages.NameRequired] = HttpStatusCodes.BadRequest,
            [PersonMessages.NameTooLong] = HttpStatusCodes.BadRequest,
            [PersonMessages.EmailRequired] = HttpStatusCodes.BadRequest,
            [PersonMessages.EmailInvalid] = HttpStatusCodes.BadRequest,
            [PersonMessages.EmailTooLong] = HttpStatusCodes.BadRequest,
            [PersonMessages.PasswordRequired] = HttpStatusCodes.BadRequest,
            [PersonMessages.PasswordTooShort] = HttpStatusCodes.BadRequest
        });
}
