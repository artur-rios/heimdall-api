using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Query.Input;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Controllers.Requests;
using ArturRios.Heimdall.WebApi.Registration;
using ArturRios.Heimdall.WebApi.Security;
using ArturRios.Mediator.Command;
using ArturRios.Mediator.Query;
using ArturRios.Output;
using ArturRios.Util.WebApi.AspNetCore;
using ArturRios.Util.WebApi.Security.Attributes;
using ArturRios.Util.WebApi.Security.Extensions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace ArturRios.Heimdall.WebApi.Controllers;

[Route("api/auth")]
public class AuthController(CommandMediator commandMediator, QueryMediator queryMediator) : Controller
{
    /// <summary>
    ///     Authenticates a person by email and password and returns a token (UC-11, FR-AU-01…07). A
    ///     <c>User</c> also sends the <c>PublicId</c> of their scope; a <c>ScopeAdmin</c> or
    ///     <c>SystemAdmin</c> sends credentials only. Open to anonymous callers — this is where a
    ///     caller gets the token every other endpoint requires. Every rejection (AF-11a…AF-11e)
    ///     answers 401 alike, so the endpoint cannot be used to enumerate accounts.
    /// </summary>
    [HttpPost("login")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingConfiguration.AuthEndpointRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<LoginCommandOutput?>>> Login(
        [FromBody] LoginCommand command)
    {
        var result = await commandMediator
            .ExecuteCommandAsync<LoginCommand, LoginCommandOutput>(command);

        return result.ToActionResult(statusMap: AuthMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Requests a password reset link (UC-12, FR-PR-01/02). A <c>User</c> also sends the
    ///     <c>PublicId</c> of their scope; a <c>ScopeAdmin</c> or <c>SystemAdmin</c> sends the email
    ///     alone, or, to be mailed from a scope they own, that scope's <c>PublicId</c> with
    ///     <c>scopeAdmin: true</c> (FR-PR-09). Open to anonymous callers — someone who has lost their
    ///     password cannot hold a token.
    /// </summary>
    /// <remarks>
    ///     Answers 200 with the same message whether or not the address belongs to anyone (AF-12a),
    ///     so the endpoint cannot be used to enumerate accounts. The only rejection is a malformed
    ///     request (400, NFR-10), which says nothing about who is registered.
    /// </remarks>
    [HttpPost("password-recovery")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingConfiguration.AuthEndpointRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<PasswordRecoveryCommandOutput?>>> PasswordRecovery(
        [FromBody] PasswordRecoveryCommand command)
    {
        var result = await commandMediator
            .ExecuteCommandAsync<PasswordRecoveryCommand, PasswordRecoveryCommandOutput>(command);

        return result.ToActionResult(statusMap: AuthMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Registers a password <c>User</c> in a scope, as the scope's registration mode allows (FR-RI-20): through a
    ///     confirmation link where the scope is open to self-registration (UC-47, FR-SR-03…FR-SR-09), or at once with
    ///     an <c>invitationCode</c> where it accepts invitations (UC-68, FR-RI-21). Open to anonymous callers —
    ///     someone without an account cannot hold a token.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Without a code (UC-47) it answers 202 with the same message whether the address was free or taken
    ///         (AF-47b), and in the same time: a pending registration is written and its link mailed, or the holder
    ///         told of the attempt, after the response, by <c>RegistrationDispatcher</c>. No <c>User</c> exists until
    ///         that link is followed (UC-14, FR-SR-07). An <c>InviteOnly</c> scope answers 403 "This scope accepts
    ///         registrations by invitation only." (AF-47n), so a client knows to ask for a code.
    ///     </para>
    ///     <para>
    ///         With a code (UC-68) the request is decided before it is answered. 201 "Your account is ready. You can
    ///         sign in now." with the new person's <c>personId</c>: the <c>User</c> exists with its address already
    ///         verified, and the code is spent, in one transaction. Every failure of the code — malformed, unknown,
    ///         used, revoked, expired, exhausted, another scope's or Heimdall's, another address's, spent by a
    ///         concurrent registration, or given to an <c>OpenWithoutInvites</c> scope — answers 400 "This invitation
    ///         code is not valid." (AF-68b); another address is charged one of the code's five wrong-address attempts
    ///         first (FR-RI-11). An address already held in the scope answers 409 "This address already has an
    ///         account. Sign in instead." and the code is not spent (AF-68c).
    ///     </para>
    ///     <para>
    ///         A missing, deleted or closed scope answers 403 "This instance is not accepting new accounts." with or
    ///         without a code (AF-47a, AF-68a); a malformed request 400 (AF-47c, AF-68d).
    ///     </para>
    /// </remarks>
    [HttpPost("register")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingConfiguration.AuthEndpointRateLimitPolicy)]
    [ProducesResponseType<DataOutput<RegisterCommandOutput>>(StatusCodes.Status201Created)]
    [ProducesResponseType<DataOutput<RegisterCommandOutput>>(StatusCodes.Status202Accepted)]
    public async Task<ActionResult<DataOutput<RegisterCommandOutput?>>> Register(
        [FromBody] RegisterCommand command)
    {
        var result = await commandMediator
            .ExecuteCommandAsync<RegisterCommand, RegisterCommandOutput>(command);

        return result.ToActionResult(statusMap: AuthMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Registers a <c>SystemAdmin</c> with a Heimdall invitation code a System Admin sent to the address (UC-69,
    ///     FR-RI-22). Open to anonymous callers — the code is the caller's whole authority — and rate-limited with the
    ///     other anonymous authentication endpoints.
    /// </summary>
    /// <remarks>
    ///     201 "Your account is ready. You can sign in now." with the new administrator's <c>personId</c>: a
    ///     <c>SystemAdmin</c> with its address already verified and no scope exists, and the code is spent, in one
    ///     transaction. While Heimdall's registration mode is <c>Closed</c> it answers 403 "Sign-up is closed." and
    ///     the code is not looked at (AF-69a). A missing code, and every failure of one — malformed, unknown, used,
    ///     revoked, expired, exhausted, a scope's, another address's (charged one of the code's five wrong-address
    ///     attempts first, FR-RI-11), or spent by a concurrent registration — answers 400 "This invitation code is
    ///     not valid." (AF-69b). An address a live <c>ScopeAdmin</c> or <c>SystemAdmin</c> holds answers 409 "This
    ///     address already has an account. Sign in instead." and the code is not spent (AF-69c). A malformed name,
    ///     email or password answers 400 with UC-06 path b's message (AF-69d).
    /// </remarks>
    [HttpPost("admin-registration")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingConfiguration.AuthEndpointRateLimitPolicy)]
    [ProducesResponseType<DataOutput<RegisterAdminCommandOutput>>(StatusCodes.Status201Created)]
    public async Task<ActionResult<DataOutput<RegisterAdminCommandOutput?>>> RegisterAdmin(
        [FromBody] RegisterAdminCommand command)
    {
        var result = await commandMediator
            .ExecuteCommandAsync<RegisterAdminCommand, RegisterAdminCommandOutput>(command);

        return result.ToActionResult(statusMap: AuthMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Registers a customer — a <c>ScopeAdmin</c> holding a customer account — with a customer invitation code a
    ///     System Admin sent to the address (UC-74, FR-BI-03). Open to anonymous callers — the code is the caller's
    ///     whole authority — and rate-limited with the other anonymous authentication endpoints.
    /// </summary>
    /// <remarks>
    ///     201 "Your account is ready. You can sign in now." with the new person's <c>personId</c>: a verified
    ///     <c>ScopeAdmin</c> with no scope and their customer account — <c>Active</c> on the invitation's free plan when
    ///     it carries one, <c>NoPlan</c> otherwise — exist, the code is spent and the address's waiting-list entry is
    ///     deleted, in one transaction. While Heimdall's registration mode is <c>Closed</c> it answers 403 "Sign-up is
    ///     closed." and the code is not looked at (AF-74a). A missing code, and every failure of one — including a
    ///     System Admin's or a scope's code — answers 400 "This invitation code is not valid." (AF-74b). An address a
    ///     live <c>ScopeAdmin</c> or <c>SystemAdmin</c> holds answers 409 "This address already has an account. Sign
    ///     in instead." and the code is not spent (AF-74c). A malformed name, email or password answers 400 with UC-06
    ///     path b's message (AF-74d).
    /// </remarks>
    [HttpPost("customer-registration")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingConfiguration.AuthEndpointRateLimitPolicy)]
    [ProducesResponseType<DataOutput<RegisterCustomerCommandOutput>>(StatusCodes.Status201Created)]
    public async Task<ActionResult<DataOutput<RegisterCustomerCommandOutput?>>> RegisterCustomer(
        [FromBody] RegisterCustomerCommand command)
    {
        var result = await commandMediator
            .ExecuteCommandAsync<RegisterCustomerCommand, RegisterCustomerCommandOutput>(command);

        return result.ToActionResult(statusMap: AuthMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Sets a new password from the reset token mailed by UC-12 (UC-13, FR-PR-03/04). Open to
    ///     anonymous callers for the same reason: the token is the only credential someone who has
    ///     lost their password can present.
    /// </summary>
    /// <remarks>
    ///     Unlike the two endpoints above, each rejection is named — unknown (AF-13c), expired
    ///     (AF-13a), and spent (AF-13b) tokens all answer 400 with their own message, as does a
    ///     malformed request (AF-13d). Nothing is disclosed by the distinction: the token identifies
    ///     no account to a caller who does not already hold it. The account is checked again when the
    ///     link is followed (AF-13e, FR-PR-08): a person restricted, deleted or anonymised since it was
    ///     mailed, or who can no longer sign in through their scope, gets exactly the unknown-token
    ///     answer, 400 "Invalid token.", and nothing is changed. A link mailed before the person's
    ///     address changed has been retired (FR-PE-17) and answers 400 "Token already used.".
    /// </remarks>
    [HttpPost("password-reset")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingConfiguration.AuthEndpointRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<ResetPasswordCommandOutput?>>> ResetPassword(
        [FromBody] ResetPasswordCommand command)
    {
        var result = await commandMediator
            .ExecuteCommandAsync<ResetPasswordCommand, ResetPasswordCommandOutput>(command);

        return result.ToActionResult(statusMap: AuthMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Confirms an email address from the verification token mailed at person creation (UC-14,
    ///     FR-EV-03). Open to anonymous callers: the person reaches this from a link in their mail
    ///     client, where they hold no bearer token — and the point of the link is that they have not
    ///     proved anything yet.
    /// </summary>
    /// <remarks>
    ///     Each rejection is named, as UC-13's are — unknown (AF-14c), expired (AF-14a), and spent
    ///     (AF-14b) tokens all answer 400 with their own message, as does a request carrying no token
    ///     at all. An address that was already verified answers 200: UC-14 defines no alternative flow
    ///     for it, and the link did what it promised. As in UC-13, the account is checked when the link
    ///     is followed (AF-14d, FR-EV-08): a person restricted, deleted or anonymised since it was
    ///     mailed, or who can no longer sign in through their scope, gets 400 "Invalid token.", and
    ///     nothing is changed. A link mailed before the person's address changed has been retired
    ///     (FR-PE-17) and answers 400 "Token already used.".
    ///     <para>
    ///         A token that names a UC-47 pending registration also needs <c>password</c>, the one chosen
    ///         at sign-up: without it the answer is 422, and with a wrong one 401, and either leaves the
    ///         registration in place — except that the 10th wrong password discards it, after which the
    ///         token answers 400 "Invalid token" (FR-SR-09). <c>password</c> is read only for pending
    ///         registrations and ignored for an ordinary verification token.
    ///     </para>
    /// </remarks>
    [HttpPost("verify-email")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingConfiguration.AuthEndpointRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<VerifyEmailCommandOutput?>>> VerifyEmail(
        [FromBody] VerifyEmailCommand command)
    {
        var result = await commandMediator
            .ExecuteCommandAsync<VerifyEmailCommand, VerifyEmailCommandOutput>(command);

        return result.ToActionResult(statusMap: AuthMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Retires the caller's outstanding verification links and mails a fresh one (UC-15,
    ///     FR-EV-04), for someone whose first link expired, was lost, or never arrived. The one
    ///     authenticated endpoint on this controller — and the reason it takes no request body: the
    ///     person is read from the bearer token, so a caller can only ever ask for their own link.
    /// </summary>
    /// <remarks>
    ///     No <c>RoleRequirement</c>: the authorization matrix grants email verification to all three
    ///     roles and withholds it from anonymous callers, which is exactly what authentication alone
    ///     enforces. An address that is already verified answers 400 (AF-15a) — unlike UC-14's
    ///     idempotent success, since a link mailed to a verified address could do nothing when clicked.
    ///     A token naming a person who no longer exists answers 404: it was validated, but there is no
    ///     address left to send to. The send is charged to the person's account-email budget, shared
    ///     with a two-factor setup code and an own email change: one per
    ///     <c>HEIMDALL_ADMIN_EMAIL_COOLDOWN_IN_SECONDS</c> (five minutes by default) and five per
    ///     day-long window from the first. Inside the cooldown it answers 429 "An email of this kind
    ///     was sent to you recently. Try again in a few minutes." (AF-15b); once the window's five are
    ///     spent, 429 "You have reached the limit for account emails. Try again later."
    ///     (AF-15c). Both carry <c>Retry-After</c>, the seconds until a send would be accepted: the
    ///     cooldown's end, or for the limit the later of the window's end and the cooldown's.
    ///     Nothing is sent either way. The
    ///     endpoint is also under the credential endpoints' rate limit, whose 429 is "Too many
    ///     requests." with a <c>Retry-After</c> header.
    /// </remarks>
    [HttpPost("resend-verification")]
    [EnableRateLimiting(RateLimitingConfiguration.AuthEndpointRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<ResendVerificationEmailCommandOutput?>>> ResendVerification()
    {
        var command = new ResendVerificationEmailCommand();
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<ResendVerificationEmailCommand, ResendVerificationEmailCommandOutput>(
                command);

        return result.ToActionResult(statusMap: AuthMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Signs a Google account up or in against a scope and returns a token (UC-25,
    ///     FR-GO-03…FR-GO-13). The caller sends the ID token they obtained from Google and the
    ///     <c>PublicId</c> of the scope they are entering; the first call for a given Google account
    ///     in a given scope creates the Google User, every later one authenticates it. Open to
    ///     anonymous callers for the same reason <c>login</c> is — this is where a Google User gets
    ///     the token every other endpoint requires. <c>nonce</c> is optional: the value the client
    ///     sent Google when it asked for the ID token. When it is present, the token's <c>nonce</c>
    ///     claim must equal it exactly (AF-25g, FR-GO-20), a client-side check that the token it
    ///     presents was issued for its own sign-in request; when it is absent or empty, nothing is
    ///     compared. Whether a token is accepted rests on its signature, issuer, audience and expiry.
    ///     <c>invitationCode</c> is optional too, and asked of a sign-up alone, by the scope's
    ///     registration mode (FR-RI-23): an <c>InviteOnly</c> scope requires the code mailed to the
    ///     Google account's address, an <c>OpenWithInvites</c> scope takes one, an
    ///     <c>OpenWithoutInvites</c> scope refuses one. A code that creates a Google User is spent.
    /// </summary>
    /// <remarks>
    ///     The 401 flows answer alike (AF-25a, AF-25d, AF-25g) with "Google authentication failed.",
    ///     as UC-11's do, so an anonymous caller cannot use the endpoint to learn which Google accounts
    ///     a scope has registered or which were deleted. AF-25b answers 403 for a missing, deleted, and
    ///     disabled scope alike — a scope is not enumerable through here either. A first sign-in whose
    ///     token does not carry <c>email_verified: true</c> creates nothing and answers 403 "Google
    ///     sign-up requires a verified email address." (AF-25f, FR-GO-07), before the address is
    ///     compared with the scope's; a Google User that already exists signs in whatever the claim
    ///     says. A sign-up to an <c>InviteOnly</c> scope without a code answers 403 "This scope accepts
    ///     registrations by invitation only." (AF-25h); a code that is not valid — for whatever cause,
    ///     a wrong address charged first (FR-RI-11) — or any code given to an <c>OpenWithoutInvites</c>
    ///     scope answers 400 "This invitation code is not valid." (AF-25i). Both come before AF-25c (409),
    ///     which is named, and discloses nothing: the caller has proved the address is theirs, and
    ///     Google vouches for it. A code given with it is not spent. A Google User that already exists
    ///     signs in with or without a code, which is then neither checked nor spent.
    /// </remarks>
    [HttpPost("google")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingConfiguration.AuthEndpointRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<GoogleSignInCommandOutput?>>> GoogleSignIn(
        [FromBody] GoogleSignInCommand command)
    {
        var result = await commandMediator
            .ExecuteCommandAsync<GoogleSignInCommand, GoogleSignInCommandOutput>(command);

        return result.ToActionResult(statusMap: AuthMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Ends the caller's Google-authenticated session (UC-26, FR-GO-18). Takes no request body for
    ///     the reason <c>resend-verification</c> does not: the Google User is read from the bearer
    ///     token, so a caller can only ever sign themselves out.
    /// </summary>
    /// <remarks>
    ///     No <c>RoleRequirement</c>, deliberately. The authorization matrix grants Google sign-out to
    ///     a Google User acting on themselves and marks it not-applicable for both administrator roles
    ///     — who can never be Google Users (FR-GO-04) — so the rule is "the caller is a live Google
    ///     User", which is data the attribute cannot see and the handler checks. It also keeps the
    ///     endpoint to the two answers UC-26 defines: 200, or 401 for every rejection. A missing or
    ///     malformed token is the other half of AF-26a and never reaches here — authentication answers
    ///     it with the same 401.
    /// </remarks>
    [HttpPost("google/sign-out")]
    public async Task<ActionResult<DataOutput<GoogleSignOutCommandOutput?>>> GoogleSignOut()
    {
        var command = new GoogleSignOutCommand();
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<GoogleSignOutCommand, GoogleSignOutCommandOutput>(command);

        return result.ToActionResult(statusMap: AuthMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Begins opting the caller into two-factor authentication (UC-36, FR-2F-01…FR-2F-03),
    ///     selecting an authenticator-app method, an email method, or both. Setup stays inactive until
    ///     confirmed by UC-37. The person acted on is always the caller themselves — read from the
    ///     bearer token, the same as <see cref="ResendVerification" />.
    /// </summary>
    /// <remarks>
    ///     No <c>RoleRequirement</c>: the authorization matrix grants two-factor setup to all three
    ///     person roles (<c>User</c>, <c>ScopeAdmin</c>, <c>SystemAdmin</c>) and withholds it from
    ///     anonymous callers, which is exactly what authentication alone enforces. AF-36b (Google User,
    ///     403) is not a role the attribute can see — a Google-issued token names a
    ///     <c>GoogleUser</c>, not a <c>Person</c> — so the handler enforces it by resolving the caller
    ///     against the <c>Person</c> table itself. The request carries the caller's
    ///     <c>currentPassword</c> (FR-2F-18), so the action sits under the credential endpoints' rate
    ///     limit, as <c>2fa/confirm</c> and <c>2fa/disable</c> do. Selecting <c>Email</c> mails a code,
    ///     charged to the account-email budget the verification resend uses: 429 "An email of this
    ///     kind was sent to you recently. Try again in a few minutes." inside the cooldown (AF-36f),
    ///     429 "You have reached the limit for account emails. Try again later." once the
    ///     window's five are spent (AF-36g), both with <c>Retry-After</c>; it is checked before the
    ///     password and charged only after it. Selecting
    ///     <c>App</c> alone is never held back by it. A missing
    ///     or wrong password answers 401 "The password or code is incorrect.", and is charged to the
    ///     account's re-authentication budget (FR-AU-13): five failures within fifteen minutes pause
    ///     the check for fifteen minutes, with the same answer.
    /// </remarks>
    [HttpPost("2fa/enable")]
    [EnableRateLimiting(RateLimitingConfiguration.AuthEndpointRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<EnableTwoFactorAuthCommandOutput?>>> EnableTwoFactorAuth(
        [FromBody] EnableTwoFactorAuthCommand command)
    {
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<EnableTwoFactorAuthCommand, EnableTwoFactorAuthCommandOutput>(command);

        return result.ToActionResult(statusMap: TwoFactorMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Confirms the caller's pending two-factor authentication setup (UC-37, FR-2F-04/05), proving
    ///     control of every method selected in UC-36 — an <c>appCode</c> if <c>AppEnabled</c>, an
    ///     <c>emailCode</c> if <c>EmailEnabled</c>, both if both. On success, activates the
    ///     configuration and returns ten recovery codes in plaintext, exactly once: sixteen characters
    ///     of Crockford's base32 (the digits and the uppercase letters but I, L, O and U), shown as
    ///     <c>XXXX-XXXX-XXXX-XXXX</c> (FR-2F-20). The person acted on
    ///     is always the caller themselves — read from the bearer token, the same as
    ///     <see cref="EnableTwoFactorAuth" />.
    /// </summary>
    /// <remarks>
    ///     No <c>RoleRequirement</c>, for the same reason <see cref="EnableTwoFactorAuth" /> has none:
    ///     the authorization matrix grants confirmation to all three person roles and withholds it from
    ///     anonymous callers, which authentication alone already enforces. AF-37a's 404 covers both "no
    ///     setup was ever initiated" and "the caller is a Google User" alike — a Google-issued token
    ///     names a <c>GoogleUser</c>, never a row this lookup could find. A missing or wrong code for
    ///     either method (AF-37b, AF-37c) answers 401 "The password or code is incorrect.", whichever
    ///     it was, and is charged to the account's re-authentication budget (FR-AU-13), whose pause
    ///     answers the same.
    /// </remarks>
    [HttpPost("2fa/confirm")]
    [EnableRateLimiting(RateLimitingConfiguration.AuthEndpointRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<ConfirmTwoFactorAuthCommandOutput?>>> ConfirmTwoFactorAuth(
        [FromBody] ConfirmTwoFactorAuthCommand command)
    {
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<ConfirmTwoFactorAuthCommand, ConfirmTwoFactorAuthCommandOutput>(command);

        return result.ToActionResult(statusMap: TwoFactorMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Completes a 2FA-gated login (UC-38, FR-2F-09) by redeeming the challenge token AF-11g
    ///     issued at login, together with an app/email code or a recovery code, for the full
    ///     authentication token. Open to anonymous callers — the caller holds no bearer token yet,
    ///     only the challenge token, which is submitted here as a plain request body field, exactly
    ///     like <see cref="ResetPassword" />'s token, never as an <c>Authorization</c> header.
    /// </summary>
    /// <remarks>
    ///     AF-38a (invalid/expired challenge token) and AF-38b/AF-38c (wrong code, or a reused
    ///     recovery code) all answer the same 401 with the same message, so this endpoint cannot be
    ///     used to distinguish a forged challenge from an expired one, or a wrong code from a
    ///     recovery code that was already spent. A recovery code is accepted with or without its
    ///     hyphens, with spaces, and in any case, and an O, I or L in a sixteen-character code reads as
    ///     0, 1 and 1; codes of the shorter <c>XXXX-XXXX</c> shape issued before keep working until used
    ///     or regenerated (FR-2F-20). <see cref="MfaPendingGuardFilter" /> is what keeps a
    ///     challenge token from working anywhere else (FR-2F-10) — it never applies here, since this
    ///     action never reads the challenge token as a bearer credential in the first place.
    /// </remarks>
    [HttpPost("2fa/verify")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingConfiguration.AuthEndpointRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<VerifyTwoFactorAuthCommandOutput?>>> VerifyTwoFactorAuth(
        [FromBody] VerifyTwoFactorAuthCommand command)
    {
        var result = await commandMediator
            .ExecuteCommandAsync<VerifyTwoFactorAuthCommand, VerifyTwoFactorAuthCommandOutput>(command);

        return result.ToActionResult(statusMap: TwoFactorMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Reissues the email code for a two-factor challenge that is still outstanding (UC-46,
    ///     FR-2F-16), so someone who never received the code UC-11 mailed can ask for another
    ///     without starting sign-in over. Open to anonymous callers and authorized by the challenge
    ///     token alone, submitted as a request body field exactly as
    ///     <see cref="VerifyTwoFactorAuth" /> takes it — never as an <c>Authorization</c> header
    ///     (FR-2F-10).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Answers <c>200 OK</c> with the same message and no data on every path — a valid
    ///         challenge, an unknown one, a forged one, an expired one, one naming a person with no
    ///         email method, and one whose reissues are spent (AF-46a…AF-46e). A response that varied
    ///         would tell an anonymous caller whether an address is registered and has email
    ///         two-factor enabled, which is the question UC-11 and UC-38 collapse their own answers
    ///         to refuse.
    ///     </para>
    ///     <para>
    ///         A genuine challenge whose reissue fails on the server is answered the same way,
    ///         whatever failed: the failure is logged, not answered, since only a genuine challenge
    ///         could meet it. Ask again, or sign in again.
    ///     </para>
    ///     <para>
    ///         The reissue lands inside the existing challenge's window and never lengthens it: a
    ///         new challenge token could only be returned for a challenge that was real, which would
    ///         be exactly that oracle.
    ///     </para>
    ///     <para>
    ///         Rate-limited like every other anonymous auth route. The address is never the caller's
    ///         to choose — it is read from the person the challenge token names — and FR-2F-13's cap
    ///         already bounds how many codes one challenge can produce, so the limiter is not what
    ///         stops this being a mail cannon. What it bounds is the unauthenticated request volume
    ///         itself, which is the same thing it bounds on <see cref="Login" /> and
    ///         <see cref="PasswordRecovery" />.
    ///     </para>
    /// </remarks>
    [HttpPost("2fa/challenge/resend")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingConfiguration.AuthEndpointRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<ResendTwoFactorChallengeCodeCommandOutput?>>>
        ResendTwoFactorChallengeCode([FromBody] ResendTwoFactorChallengeCodeCommand command)
    {
        var result = await commandMediator
            .ExecuteCommandAsync<ResendTwoFactorChallengeCodeCommand,
                ResendTwoFactorChallengeCodeCommandOutput>(command);

        return result.ToActionResult(statusMap: TwoFactorMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Turns off the caller's own two-factor authentication (UC-39, FR-2F-11), requiring both the
    ///     caller's current password and a valid second factor — an app/email code or a recovery
    ///     code — exactly as hard to satisfy as a login. On success, permanently removes the
    ///     <c>TWO_FACTOR_AUTH</c> row and its recovery codes. The person acted on is always the
    ///     caller themselves — read from the bearer token, the same as <see cref="EnableTwoFactorAuth" />.
    /// </summary>
    /// <remarks>
    ///     No <c>RoleRequirement</c>, for the same reason <see cref="EnableTwoFactorAuth" /> has none:
    ///     the authorization matrix grants disabling two-factor authentication to all three person
    ///     roles and withholds it from anonymous callers, which authentication alone already enforces.
    ///     AF-39a answers 404 (not active). AF-39b and AF-39c — a wrong password and a wrong second
    ///     factor — answer the same 401, "The password or code is incorrect.", so the answer never
    ///     says which was wrong; a paused re-authentication budget (FR-AU-13) answers it too.
    ///     <c>recoveryCode</c> is matched as <c>2fa/verify</c> matches it: <c>XXXX-XXXX-XXXX-XXXX</c>,
    ///     with or without hyphens, with spaces, in any case, an O, I or L read as 0, 1 and 1, and
    ///     the shorter <c>XXXX-XXXX</c> codes issued before still accepted (FR-2F-20).
    /// </remarks>
    [HttpPost("2fa/disable")]
    [EnableRateLimiting(RateLimitingConfiguration.AuthEndpointRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<DisableTwoFactorAuthCommandOutput?>>> DisableTwoFactorAuth(
        [FromBody] DisableTwoFactorAuthCommand command)
    {
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<DisableTwoFactorAuthCommand, DisableTwoFactorAuthCommandOutput>(command);

        return result.ToActionResult(statusMap: TwoFactorMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Invalidates the caller's current recovery codes and issues a fresh set of ten (UC-40,
    ///     FR-2F-12), requiring a valid second factor — an app/email code or one of the caller's
    ///     remaining recovery codes — verified exactly as <see cref="VerifyTwoFactorAuth" /> verifies
    ///     one. On success, every existing <c>TWO_FACTOR_RECOVERY_CODE</c> row for the caller is
    ///     removed, including any still unused, and replaced with ten new ones of the current
    ///     <c>XXXX-XXXX-XXXX-XXXX</c> shape (FR-2F-20) — which is also how a person holding the shorter
    ///     <c>XXXX-XXXX</c> codes issued before gets the stronger ones. The person acted on is
    ///     always the caller themselves — read from the bearer token, the same as
    ///     <see cref="EnableTwoFactorAuth" />.
    /// </summary>
    /// <remarks>
    ///     No <c>RoleRequirement</c>, for the same reason <see cref="EnableTwoFactorAuth" /> has none:
    ///     the authorization matrix grants regenerating recovery codes to all three person roles and
    ///     withholds it from anonymous callers, which authentication alone already enforces. AF-40a
    ///     (404, not active) reuses UC-39's "not active" message; AF-40b (401, second factor invalid,
    ///     or a paused re-authentication budget, FR-AU-13) answers "The password or code is
    ///     incorrect.", as every re-authentication does.
    /// </remarks>
    [HttpPost("2fa/recovery-codes/regenerate")]
    [EnableRateLimiting(RateLimitingConfiguration.AuthEndpointRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<RegenerateRecoveryCodesCommandOutput?>>> RegenerateRecoveryCodes(
        [FromBody] RegenerateRecoveryCodesCommand command)
    {
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<RegenerateRecoveryCodesCommand, RegenerateRecoveryCodesCommandOutput>(command);

        return result.ToActionResult(statusMap: TwoFactorMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Returns a copy of everything held about the caller (UC-41, GDPR Art. 15 and 20, LGPD Art.
    ///     18 II and V).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         No <c>RoleRequirement</c>: access and portability are rights of the data subject
    ///         rather than privileges of a role, and a Google User has them as much as a person.
    ///     </para>
    ///     <para>
    ///         <b><c>POST</c>, for a read.</b> Two reasons. A <c>GET</c> response is cacheable, and
    ///         this one is a document containing everything about a person — exactly what must never
    ///         sit in a proxy or browser cache. And the export is the highest-value action a stolen
    ///         token can take, so it has to reach the audit trail, which in this codebase means
    ///         being a command.
    ///     </para>
    ///     <para>
    ///         The subject is the token's. There is no path parameter and no body field naming an
    ///         identity, so one caller cannot export another's data.
    ///     </para>
    ///     <para>
    ///         Reachable by a subject whose processing is restricted, or who is suspended pending
    ///         erasure (NFR-24): the right to a copy does not depend on the account's standing.
    ///     </para>
    /// </remarks>
    [HttpPost("data-export")]
    [DataSubjectRight]
    public async Task<ActionResult<DataOutput<DataExportCommandOutput?>>> ExportMyData()
    {
        var command = new ExportMyDataCommand();
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<ExportMyDataCommand, DataExportCommandOutput>(command);

        // A copy of everything about one person must not be cached anywhere on its way back.
        Response.Headers.CacheControl = "no-store";

        return result.ToActionResult(statusMap: ErasureMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Requests erasure of the caller's own identity (UC-42, GDPR Art. 17, LGPD Art. 18 VI).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         No <c>RoleRequirement</c>: every role, and a Google User, may ask to be erased — it is
    ///         a right of the data subject rather than a privilege of a role. Authentication alone
    ///         enforces what matters, which is that somebody is asking for themselves.
    ///     </para>
    ///     <para>
    ///         The subject is never named in the request. There is no path parameter and no body
    ///         field for it, so the endpoint has no shape in which one identity could ask for
    ///         another's erasure.
    ///     </para>
    ///     <para>
    ///         The body carries a credential, and which one depends on the caller: a person presents
    ///         their password, a Google User a freshly issued Google ID token. A bearer token alone
    ///         is not enough for an irreversible operation. Because it verifies a password, this
    ///         endpoint is governed by NFR-18 rather than NFR-05.
    ///     </para>
    ///     <para>
    ///         Reachable by a subject whose processing is restricted (NFR-24), and a successful request
    ///         lifts that restriction — without the Art. 18(3) notice, since the subject is lifting
    ///         their own — so the erasure is not held behind it; <c>restrictionLifted</c> in the
    ///         response says whether it did. A suspended identity
    ///         reaches the handler too, and is answered by AF-42c (409) if it asked already, AF-42b
    ///         (403) otherwise.
    ///     </para>
    /// </remarks>
    [HttpPost("erasure-request")]
    [DataSubjectRight]
    [EnableRateLimiting(RateLimitingConfiguration.AuthEndpointRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<RequestErasureCommandOutput?>>> RequestErasure(
        [FromBody] RequestErasureCommand command)
    {
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<RequestErasureCommand, RequestErasureCommandOutput>(command);

        return result.ToActionResult(statusMap: ErasureMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Restricts processing of the caller's own identity (UC-44, GDPR Art. 18, LGPD Art. 18
    ///     III–IV) — suspended without being deleted, while something about it is disputed.
    /// </summary>
    /// <remarks>
    ///     No credential is required, unlike UC-42's erasure request. A restriction destroys
    ///     nothing and is liftable, and somebody asking for one may be doing so precisely because
    ///     they believe the account is compromised — demanding the password of a person in that
    ///     position would be the wrong way round. Reachable by a suspended subject (UC-44), and by a
    ///     restricted one, who is answered by AF-44a (409).
    /// </remarks>
    [HttpPost("processing-restriction")]
    [DataSubjectRight]
    public async Task<ActionResult<DataOutput<RestrictProcessingCommandOutput?>>> RestrictProcessing(
        [FromBody] RestrictProcessingCommand command)
    {
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<RestrictProcessingCommand, RestrictProcessingCommandOutput>(command);

        return result.ToActionResult(statusMap: ErasureMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Re-applies erasure to identities a database restore brought back (NFR-25). System Admin
    ///     only.
    /// </summary>
    /// <remarks>
    ///     A step in the restore runbook rather than an everyday operation. The identifiers come
    ///     from the erasure ledger the anonymisation pass writes to the logs, which is the only copy
    ///     a restore cannot roll back.
    /// </remarks>
    [HttpPost("erasure-reconciliation")]
    [RoleRequirement((int)Roles.SystemAdmin)]
    public async Task<ActionResult<DataOutput<ReapplyErasuresCommandOutput?>>> ReapplyErasures(
        [FromBody] ReapplyErasuresCommand command)
    {
        HttpContext.ApplyActor(command);

        var result = await commandMediator
            .ExecuteCommandAsync<ReapplyErasuresCommand, ReapplyErasuresCommandOutput>(command);

        return result.ToActionResult(statusMap: ErasureMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Lifts a restriction on processing (UC-45, GDPR Art. 18(3)).
    /// </summary>
    /// <remarks>
    ///     No <c>RoleRequirement</c>, because the rule is data-dependent: a subject of any role may
    ///     lift their own, and only a System Admin may lift somebody else's. The handler decides,
    ///     and it informs the subject first in the second case — Art. 18(3) makes that a
    ///     precondition of the act rather than a courtesy afterwards, so a failed notification
    ///     refuses the lift. The subject can reach this with a restricted identity — it is how they
    ///     lift their own (NFR-24) — but a System Admin who is restricted or suspended may not lift
    ///     anyone else's (AF-45c, 403).
    /// </remarks>
    [HttpPost("processing-restriction/lift")]
    [DataSubjectRight]
    public async Task<ActionResult<DataOutput<LiftProcessingRestrictionCommandOutput?>>>
        LiftProcessingRestriction([FromBody] LiftProcessingRestrictionCommand command)
    {
        HttpContext.ApplyActor(command);
        command.ActingSubjectRightsOnly = HttpContext.GetUser<IdentityUser>()!.SubjectRightsOnly;

        var result = await commandMediator
            .ExecuteCommandAsync<LiftProcessingRestrictionCommand, LiftProcessingRestrictionCommandOutput>(command);

        return result.ToActionResult(statusMap: ErasureMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Lists the erasure requests that have not yet been carried out (UC-43). System Admin only.
    /// </summary>
    /// <remarks>
    ///     A Scope Admin is deliberately excluded, though they administer their scope's users: which
    ///     of them has asked to be erased is not something the request entitles anyone to know, and
    ///     most requests need no human at all. This queue exists for the ones NFR-12 blocks, which
    ///     need an owner transferred before they can proceed.
    /// </remarks>
    [HttpGet("erasure-requests")]
    [RoleRequirement((int)Roles.SystemAdmin)]
    public async Task<ActionResult<PaginatedOutput<ErasureRequestOutput>>> ListErasureRequests(
        [FromQuery] ListErasureRequestsQuery query)
    {
        HttpContext.ApplyActor(query);

        var result = await queryMediator
            .ExecutePaginatedQueryAsync<ListErasureRequestsQuery, ErasureRequestOutput>(query, HttpContext.RequestAborted);

        return result.ToActionResult(statusMap: ErasureMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Reports the caller's own two-factor authentication status (FR-2F-15): whether it is
    ///     active, which methods are configured, and how many recovery codes remain unused. The
    ///     person read is always the caller themselves — taken from the bearer token, the same as
    ///     <see cref="EnableTwoFactorAuth" /> — so a configuration is never addressed by an
    ///     identifier in a path.
    /// </summary>
    /// <remarks>
    ///     No <c>RoleRequirement</c>, for the same reason its <c>POST</c> siblings have none: the
    ///     authorization matrix grants two-factor management to all three person roles and withholds
    ///     it from anonymous callers, which authentication alone enforces. A caller with no
    ///     configuration is answered 200 with every flag false; a Google User is answered 403, since
    ///     FR-2F-01 makes them permanently ineligible.
    /// </remarks>
    [HttpGet("2fa")]
    public async Task<ActionResult<DataOutput<TwoFactorStatusOutput?>>> GetTwoFactorStatus()
    {
        var query = new GetTwoFactorStatusQuery();
        HttpContext.ApplyActor(query);

        var result = await queryMediator
            .ExecuteQueryAsync<GetTwoFactorStatusQuery, TwoFactorStatusOutput>(query, HttpContext.RequestAborted);

        return result.ToActionResult(statusMap: TwoFactorMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Says whether an invitation code would be accepted for a target now (UC-67, FR-RI-18): <c>valid</c> with
    ///     the invitation's <c>expiresAt</c>, or <c>valid: false</c> and nothing else, alike for every cause —
    ///     unknown, used, revoked, expired, exhausted, another target's, or a target that does not accept
    ///     invitations. No <c>scopeId</c> names Heimdall. Open to anonymous callers, by <c>POST</c> so the code
    ///     stays out of access logs; it charges no wrong-address attempt and never returns the address.
    /// </summary>
    [HttpPost("invitations/check")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingConfiguration.AuthEndpointRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<InvitationCodeCheckOutput?>>> CheckInvitationCode(
        [FromBody] CheckInvitationCodeRequest request)
    {
        // Mapped rather than bound as the query, so BaseQuery's paging fields stay out of the contract.
        var query = new CheckInvitationCodeQuery { Code = request.Code, ScopeId = request.ScopeId, Kind = request.Kind };

        var result = await queryMediator
            .ExecuteQueryAsync<CheckInvitationCodeQuery, InvitationCodeCheckOutput>(query, HttpContext.RequestAborted);

        return result.ToActionResult(statusMap: RegistrationInvitationMessageMap.StatusCodes);
    }

    /// <summary>
    ///     Looks up a target's registration mode (FR-RI-19) so a sign-up page knows whether to ask for a code: a
    ///     scope's, <c>Closed</c> for a scope that is missing or logically deleted alike, or Heimdall's when no
    ///     <c>scopeId</c> is given. Open to anonymous callers; it reveals nothing about any person.
    /// </summary>
    /// <param name="scopeId">The scope's public id; none looks up Heimdall's mode.</param>
    [HttpGet("registration-mode")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingConfiguration.AuthEndpointRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<RegistrationModeOutput?>>> GetRegistrationMode(
        [FromQuery(Name = "scopeId")] Guid? scopeId)
    {
        // Mapped rather than bound as the query, so BaseQuery's paging fields stay out of the contract.
        var query = new GetRegistrationModeQuery { ScopeId = scopeId };

        var result = await queryMediator
            .ExecuteQueryAsync<GetRegistrationModeQuery, RegistrationModeOutput>(query, HttpContext.RequestAborted);

        return result.ToActionResult(statusMap: RegistrationInvitationMessageMap.StatusCodes);
    }
}
