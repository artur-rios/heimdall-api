namespace ArturRios.Heimdall.Shared.Messages;

/// <summary>
///     Canonical messages produced by the scope use cases (commands and queries). Every message that
///     reaches a caller is declared here so it can be validated against and mapped to an HTTP status
///     code in <see cref="ScopeMessageMap" />.
/// </summary>
public static class ScopeMessages
{
    /// <summary>UC-01 success: the scope was created.</summary>
    public const string ScopeCreatedSuccessfully = "Scope created successfully.";

    /// <summary>UC-03 success: the scope was updated.</summary>
    public const string ScopeUpdatedSuccessfully = "Scope updated successfully.";

    /// <summary>UC-04 success: the scope was logically deleted (also used for the AF-04b idempotent no-op).</summary>
    public const string ScopeDeletedSuccessfully = "Scope deleted successfully.";

    /// <summary>UC-05 success: the scope was permanently (hard) deleted.</summary>
    public const string ScopeHardDeletedSuccessfully = "Scope hard deleted successfully.";

    /// <summary>UC-02 success: a single scope was retrieved.</summary>
    public const string ScopeRetrievedSuccessfully = "Scope retrieved successfully.";

    /// <summary>UC-02 success: a list of scopes was retrieved.</summary>
    public const string ScopesRetrievedSuccessfully = "Scopes retrieved successfully.";

    /// <summary>AF-02a: the requested scope does not exist (or is logically deleted and not requested).</summary>
    public const string ScopeNotFound = "Scope not found.";

    /// <summary>AF-02b: the caller is not allowed to view the requested scope.</summary>
    public const string NotAuthorizedToViewScope = "You are not allowed to view this scope.";

    /// <summary>AF-02b (read b): the caller's role has no scope listing — only System Admins and Scope Admins do.</summary>
    public const string NotAuthorizedToListScopes = "You are not allowed to list scopes.";

    /// <summary>AF-01b: the scope name was not supplied.</summary>
    public const string NameRequired = "Scope name is required.";

    /// <summary>AF-01b: the scope name is longer than the column that stores it.</summary>
    public const string NameTooLong = "Scope name must be at most 200 characters.";

    /// <summary>AF-01b: the scope description is longer than the column that stores it.</summary>
    public const string DescriptionTooLong = "Scope description must be at most 500 characters.";

    /// <summary>AF-01b: no owner was supplied.</summary>
    public const string AtLeastOneOwnerRequired = "At least one owner must be specified.";

    /// <summary>AF-01a: a scope with the requested name already exists.</summary>
    public const string NameAlreadyExists = "A scope with this name already exists.";

    /// <summary>
    ///     AF-01d: an owner does not reference an existing, non-deleted administrator — a ScopeAdmin
    ///     or a SystemAdmin (FR-SC-08).
    /// </summary>
    public const string OwnerNotValidScopeAdmin =
        "One or more owners do not reference an existing, non-deleted Scope Admin or System Admin.";

    /// <summary>UC-24 success: the scope's Google Sign-In setting was changed.</summary>
    public const string GoogleSignInUpdatedSuccessfully = "Google Sign-In setting updated successfully.";

    /// <summary>UC-47 success: the scope's self-registration setting was changed.</summary>
    public const string SelfRegistrationUpdatedSuccessfully = "Self-registration setting updated successfully.";

    /// <summary>Success: the scope's verification and password-reset link bases were changed.</summary>
    public const string EmailLinksUpdatedSuccessfully = "Email links updated successfully.";

    /// <summary>UC-62 success: the scope's registration mode was changed.</summary>
    public const string RegistrationModeUpdatedSuccessfully = "Registration mode updated successfully.";

    /// <summary>
    ///     AF-62a, AF-63a (NFR-10): the request named no mode, or a number that names none. A name that is no
    ///     mode fails to parse and answers <see cref="RequestMessages" />' malformed request instead.
    /// </summary>
    public const string RegistrationModeRequired = "Registration mode is required.";

    /// <summary>
    ///     AF-62d (FR-RI-03): closing a scope, by UC-62 or by <c>false</c> on the self-registration toggle, while
    ///     its Google sign-in is on. Neither setting is switched to make room for the other.
    /// </summary>
    public const string CloseRequiresGoogleSignInOff = "Turn off Google sign-in before closing registration.";

    /// <summary>UC-24 (FR-RI-03): enabling Google sign-in on a <c>Closed</c> scope. The mode is not opened for it.</summary>
    public const string GoogleSignInRequiresOpenRegistration =
        "Open the scope's registration before enabling Google sign-in.";

    /// <summary>
    ///     AF-24b: a Scope Admin acted on a scope they do not own. Same wording as the
    ///     <c>NotScopeOwner</c> of <see cref="PersonMessages" /> and <see cref="ApplicationMessages" />
    ///     so every controller answers an unowned scope identically.
    /// </summary>
    public const string NotScopeOwner = "You are not an owner of the target scope.";

    /// <summary>UC-24 (NFR-10): the Google Sign-In request did not say which value to set.</summary>
    public const string EnabledRequired = "Enabled is required.";

    /// <summary>
    ///     AF-03e (NFR-23): the tenant asked for consent as its lawful basis. Refused because
    ///     consent must be withdrawable as easily as it is given (GDPR Art. 7(3)) and no withdrawal
    ///     path exists — recording it would be recording a basis the system cannot honour.
    /// </summary>
    public const string ConsentBasisNotSupported =
        "Consent is not available as a lawful basis: no withdrawal mechanism exists.";

    /// <summary>AF-03f: the privacy notice URI is not a well-formed absolute URI.</summary>
    public const string PrivacyNoticeUriInvalid = "The privacy notice URI must be an absolute URL.";

    /// <summary>
    ///     A scope email link is not an absolute http or https URL of at most 2048 characters. The
    ///     scheme is named because a leading-slash path parses as an absolute <c>file://</c> URI on
    ///     Unix, and an emailed link to the host's disk is no link at all.
    /// </summary>
    public const string EmailLinkInvalid =
        "Email links must be absolute http or https URLs of at most 2048 characters.";

    /// <summary>FR-SR-16: the scope's sender address is not one valid email address that fits its column.</summary>
    public const string SenderAddressInvalid = "The sender address must be one valid email address.";

    /// <summary>
    ///     FR-SR-16: the scope's sender name is longer than 64 characters once trimmed, or holds a control character or
    ///     a character that would let it read as an address.
    /// </summary>
    public const string SenderNameInvalid =
        "The sender name must be 1 to 64 characters, with no line breaks or invisible characters and none of \" < > @ \\.";

    /// <summary>
    ///     FR-SR-16, TH-71: Hermes lists every address Heimdall may use, first-party applications' included, so only
    ///     a System Admin assigns a scope its sender; an owner may send the stored one back unchanged.
    /// </summary>
    public const string SenderSystemAdminOnly = "Only a System Admin may change a scope's email sender.";

    /// <summary>FR-SR-16: Hermes does not list the address among those Heimdall may send from.</summary>
    public const string SenderNotListed = "Heimdall may not send from this address.";

    /// <summary>FR-SR-16: Hermes could not be asked whether Heimdall may send from the address.</summary>
    public const string EmailServiceUnreachable = "The email service could not be reached. Nothing was changed.";

    /// <summary>AF-03g: the lawful basis value names no member of the enum.</summary>
    public const string LegalBasisUnknown = "The lawful basis is not one this system recognises.";

    /// <summary>
    ///     UC-49 main flow and AF-49c: the scope's pending self-registrations were listed — possibly
    ///     none, which is an empty page rather than a refusal.
    /// </summary>
    public const string PendingRegistrationsRetrieved = "Pending registrations retrieved.";

    /// <summary>UC-50 main flow: the pending registration was removed, so its link no longer works.</summary>
    public const string PendingRegistrationDiscarded = "Pending registration discarded.";

    /// <summary>
    ///     AF-50c: no pending registration with that id belongs to the scope. A registration of another
    ///     scope answers exactly like a missing one, and so does one confirmed or purged a moment before.
    /// </summary>
    public const string PendingRegistrationNotFound = "Pending registration not found.";
}
