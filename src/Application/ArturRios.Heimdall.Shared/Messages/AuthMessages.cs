namespace ArturRios.Heimdall.Shared.Messages;

/// <summary>
///     Canonical messages produced by the authentication use cases. Each is mapped to an HTTP status
///     code in <see cref="AuthMessageMap" />.
/// </summary>
public static class AuthMessages
{
    /// <summary>
    ///     The process was already running as many password derivations as it permits at once, and
    ///     none finished in time (Threat Model TH-03). A load condition, not a rejection: nothing is
    ///     wrong with the request and the caller should retry.
    /// </summary>
    /// <remarks>
    ///     Deliberately says nothing about the account. Every endpoint that derives a password can
    ///     answer this, whether or not the address exists, so it reveals no more than a timeout
    ///     would — the same reasoning that gives AF-11a…AF-11e one shared message.
    /// </remarks>
    public const string AuthenticationTemporarilyUnavailable =
        "The service is busy verifying credentials. Try again shortly.";

    /// <summary>UC-11 success: the person was authenticated and a token issued.</summary>
    public const string LoginSuccessful = "Login successful.";

    /// <summary>
    ///     AF-11g (FR-2F-07): the password check passed, but the person has active two-factor
    ///     authentication, so a challenge token was issued instead of a full one — see UC-38.
    /// </summary>
    public const string TwoFactorRequired = "Two-factor verification required.";

    /// <summary>
    ///     UC-11, UC-25 and UC-38 for a restricted identity (NFR-24): the credential checked out, but
    ///     processing is restricted, so the token issued admits only the endpoints through which the
    ///     subject exercises their own rights (UC-41, UC-42, UC-44, UC-45). Only somebody holding the
    ///     account's credential learns of the restriction — every refusal still answers alike.
    /// </summary>
    public const string SubjectRightsOnlySignIn =
        "Signed in with access limited to your data-protection rights, because processing of your identity is restricted.";

    /// <summary>
    ///     UC-11 AF-11a…AF-11e: the credentials were not accepted. Deliberately one message for all
    ///     five conditions — unknown person, wrong password, deleted person, deleted scope, and a
    ///     Scope Admin whose every owned scope is deleted — so a caller cannot use the login
    ///     endpoint to discover which emails exist, which accounts are deleted, or which scopes are
    ///     gone.
    /// </summary>
    public const string InvalidCredentials = "Invalid credentials.";

    /// <summary>
    ///     FR-AU-13: a re-authentication under a bearer token was refused — enabling, confirming or
    ///     disabling two-factor authentication, regenerating recovery codes, changing one's own email,
    ///     or a person requesting erasure. Deliberately one message, and one status, for a wrong or
    ///     missing password, a wrong, missing or already-used code, and a paused budget, so the answer
    ///     says neither which of the two credentials was wrong nor whether any was compared at all.
    /// </summary>
    public const string PasswordOrCodeIncorrect = "The password or code is incorrect.";

    /// <summary>AF-11f: email was not supplied.</summary>
    public const string EmailRequired = "Email is required.";

    /// <summary>AF-11f: email is not a valid address.</summary>
    public const string EmailInvalid = "Email is not valid.";

    /// <summary>AF-11f: password was not supplied.</summary>
    public const string PasswordRequired = "Password is required.";

    /// <summary>
    ///     UC-12 main flow and AF-12a: the recovery request was accepted. Deliberately the same
    ///     message whether or not the email belongs to anyone — a caller who cannot already log in
    ///     learns nothing about which addresses are registered.
    /// </summary>
    public const string PasswordRecoveryRequested = "If the email exists, a reset link has been sent.";

    /// <summary>UC-47 main flow and AF-47b — the same answer whether or not the address was free.</summary>
    public const string RegistrationRequested =
        "If this address can be registered, we've sent it an email. Follow it, then sign in.";

    /// <summary>UC-47 AF-47a — the scope is missing, deleted, or closed to self-registration.</summary>
    public const string RegistrationUnavailable = "This instance is not accepting new accounts.";

    /// <summary>
    ///     UC-47 AF-47n and UC-68 AF-68e (FR-RI-20): the scope is <c>InviteOnly</c> and no code was given, so a
    ///     client knows to ask for one. The scope is addressed by an unguessable identifier, so naming its mode
    ///     discloses nothing about any person.
    /// </summary>
    public const string RegistrationByInvitationOnly = "This scope accepts registrations by invitation only.";

    /// <summary>
    ///     UC-68 AF-68b and UC-69 AF-69b (FR-RI-20): one answer for every cause — missing, malformed, unknown,
    ///     used, revoked, expired, exhausted, another target's, another address's (charged first, FR-RI-11), spent
    ///     by a concurrent registration, or given to a target that takes no invitations — so a caller holding a
    ///     leaked code learns nothing about whom it was for.
    /// </summary>
    public const string InvitationCodeInvalid = "This invitation code is not valid.";

    /// <summary>
    ///     UC-68 AF-68c and UC-69 AF-69c (FR-RI-21): the invited address is already held in the target, and the
    ///     code is not spent. Named, because the caller has shown they hold the code mailed to that address.
    /// </summary>
    public const string AddressAlreadyRegistered = "This address already has an account. Sign in instead.";

    /// <summary>UC-68 and UC-69 main flow (FR-RI-21): the identity was created verified, and can sign in at once.</summary>
    public const string AccountCreated = "Your account is ready. You can sign in now.";

    /// <summary>UC-69 AF-69a (FR-RI-22): Heimdall's registration mode is <c>Closed</c>; the code is not looked at.</summary>
    public const string AdminRegistrationClosed = "Sign-up is closed.";

    /// <summary>
    ///     An anonymous sign-up into a billed scope whose account is not in force or is full (FR-BI-05): one answer, so
    ///     the scope's users learn nothing about its owner's plan.
    /// </summary>
    public const string ScopeNotAcceptingAccounts = "This app isn't accepting new accounts right now.";

    /// <summary>UC-47 confirmation — a pending registration's link needs the password chosen at sign-up.</summary>
    public const string ConfirmationPasswordRequired =
        "Enter the password you chose when you signed up to finish creating your account.";

    /// <summary>UC-47 confirmation — the password does not match the pending registration's.</summary>
    public const string ConfirmationPasswordIncorrect =
        "That password does not match the one chosen when signing up.";

    /// <summary>UC-47 — a register request must name the scope it registers into.</summary>
    public const string ScopeRequired = "Scope is required.";

    /// <summary>UC-13 success: the password was changed and the token consumed.</summary>
    public const string PasswordResetSuccessful = "Password reset successfully.";

    /// <summary>
    ///     AF-13c and AF-14c: no token matches the one supplied. Unlike UC-11 and UC-12, the two
    ///     token-spending use cases name each rejection separately, and there is nothing to hide by
    ///     doing so: the value is a 48-character random string, so a caller holding one already knows
    ///     it was issued to them, and a caller guessing learns only that their guess was wrong.
    /// </summary>
    /// <remarks>
    ///     Shared by UC-13 and UC-14 because both specify the same wording. <see cref="AuthMessageMap" />
    ///     is keyed by the message string, so a second constant holding the same value could not be
    ///     mapped to a status code at all.
    /// </remarks>
    public const string TokenInvalid = "Invalid token.";

    /// <summary>
    ///     AF-13a and AF-14a: the token was issued but its lifetime has run out (FR-PR-04, FR-EV-02).
    /// </summary>
    public const string TokenExpired = "Token expired.";

    /// <summary>
    ///     AF-13b and AF-14b: the token has already been spent — on a password reset (FR-PR-04) or an
    ///     email verification (FR-EV-03) — and cannot be spent twice.
    /// </summary>
    public const string TokenAlreadyUsed = "Token already used.";

    /// <summary>AF-13d, and UC-14's input validation (NFR-10): the token was not supplied.</summary>
    public const string TokenRequired = "Token is required.";

    /// <summary>
    ///     AF-13d: the new password is shorter than the minimum. UC-11 deliberately has no such rule —
    ///     a short password there is a wrong password — but UC-13 sets one, so the same floor that
    ///     applies when a person is created (UC-06) applies when their password is replaced.
    /// </summary>
    public const string PasswordTooShort = "Password must be at least 8 characters.";

    /// <summary>
    ///     UC-14 success: the address was confirmed and the token consumed (FR-EV-03). Also the answer
    ///     when the address was already verified — UC-14 defines no alternative flow for that, and the
    ///     caller's link did exactly what it promised.
    /// </summary>
    public const string EmailVerifiedSuccessfully = "Email verified.";

    /// <summary>
    ///     UC-15 success: the outstanding verification links were retired and a fresh one issued and
    ///     mailed (FR-EV-04). Says nothing about delivery — <c>MailgunSender</c> logs a failed send
    ///     rather than propagating it, and the token is persisted either way.
    /// </summary>
    public const string VerificationEmailSent = "Verification email sent.";

    /// <summary>
    ///     AF-15a: the address is already verified, so there is nothing a new link could do when
    ///     clicked. The counterpart of UC-14's decision to verify an already-verified address
    ///     idempotently — that is about spending a token, this is about asking for one.
    /// </summary>
    public const string EmailAlreadyVerified = "Email already verified.";

    /// <summary>
    ///     AF-15b, AF-36f and AF-08j: the person's own requests had an account email sent within the
    ///     cooldown (FR-PE-16) — a verification link, a two-factor setup code, or an email-change
    ///     notice — so nothing was sent and, for an email change, nothing changed. The self-service
    ///     wording of <see cref="PersonMessages.AccountEmailSentRecently" />, with the same status.
    /// </summary>
    public const string EmailSentRecently =
        "An email of this kind was sent to you recently. Try again in a few minutes.";

    /// <summary>
    ///     AF-15c, AF-36g and AF-08j: the person's own requests have already had the window's account
    ///     emails sent (FR-PE-16), so nothing was sent and, for an email change, nothing changed.
    ///     The same status as <see cref="EmailSentRecently" />. The wait can be minutes or hours, so
    ///     the message names none; the <c>Retry-After</c> header carries it.
    /// </summary>
    public const string AccountEmailLimitReached =
        "You have reached the limit for account emails. Try again later.";

    /// <summary>
    ///     UC-15: the bearer token names a person who no longer exists. Reachable because
    ///     authentication runs in <c>ClaimsOnly</c> mode — no database read per request — so a valid
    ///     token outlives a hard deletion (UC-10).
    /// </summary>
    /// <remarks>
    ///     Holds the same value as <see cref="PersonMessages.PersonNotFound" />, which answers the same
    ///     fact for the person use cases. The two message maps are separate dictionaries, so unlike the
    ///     token messages shared by UC-13 and UC-14 this costs no key collision.
    /// </remarks>
    public const string PersonNotFound = "Person not found.";

    /// <summary>
    ///     UC-25 success: the Google ID token was verified and an authentication token issued — for a
    ///     Google User just created from the token's claims (sign-up, FR-GO-09) or one that already
    ///     existed (sign-in, FR-GO-10). One message for both halves, since the use case makes no
    ///     distinction to the caller and the response body is the same either way.
    /// </summary>
    public const string GoogleSignInSuccessful = "Google sign-in successful.";

    /// <summary>
    ///     UC-25 AF-25a and AF-25d, and UC-26 AF-26a: the caller was not authenticated. Deliberately
    ///     one message for every condition — a token that fails verification (FR-GO-11), a Google User
    ///     that has been logically deleted (FR-GO-12), and a sign-out whose token names no live Google
    ///     User at all — for the reason UC-11 collapses its five rejections: a distinguishable answer
    ///     would let a caller discover which accounts a scope has registered and which of them are
    ///     deleted.
    /// </summary>
    public const string GoogleAuthenticationFailed = "Google authentication failed.";

    /// <summary>
    ///     UC-26 success (FR-GO-18): the caller held a live Google session and it is now over. Under
    ///     this project's stateless token strategy nothing was revoked — the message is the
    ///     instruction to discard the token, per UC-26 step 2.
    /// </summary>
    public const string GoogleSignOutSuccessful = "Google sign-out successful.";

    /// <summary>
    ///     UC-25 AF-25b: the target scope does not exist, is logically deleted, or has Google Sign-In
    ///     switched off (FR-GO-03, FR-GO-13). Answered alike for all three, so the endpoint cannot be
    ///     used to enumerate scopes or read their settings — a caller who may sign in learns that they
    ///     may, and no one else learns anything.
    /// </summary>
    public const string GoogleSignInUnavailable = "Google sign-in is not available for this scope.";

    /// <summary>
    ///     UC-25 AF-25f: the token is genuine but Google does not vouch for its address — the
    ///     <c>email_verified</c> claim is <c>false</c> or absent — and no Google User exists for it in
    ///     the scope yet, so none is created (FR-GO-07). An address nobody has proved may not hold a
    ///     place in a scope. Checked before the address is compared with the scope's, so such a
    ///     token learns nothing about which addresses a scope holds. A Google User that already
    ///     exists still signs in.
    /// </summary>
    public const string GoogleEmailNotVerified = "Google sign-up requires a verified email address.";

    /// <summary>
    ///     UC-25 AF-25c: the address on the verified token is already used within the scope, by
    ///     another Google User or by a <c>User</c> person (FR-GO-07). Unlike AF-25a/AF-25d this is
    ///     named separately, and nothing is disclosed by that: the caller has proved to Google that
    ///     the address is theirs, so being told it is taken tells them only about themselves.
    /// </summary>
    /// <remarks>
    ///     Holds the same value as <see cref="PersonMessages.EmailAlreadyExists" /> — the same fact,
    ///     answered by a different use case — which costs nothing because the two message maps are
    ///     separate dictionaries. The same arrangement as <see cref="PersonNotFound" />.
    /// </remarks>
    public const string EmailAlreadyExists = "A person with this email already exists.";
}
