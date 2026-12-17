using System.ComponentModel.DataAnnotations;
using System.Linq.Expressions;
using ArturRios.Data.Relational.Core.Entities;
using ArturRios.Heimdall.Domain.Email;
using ArturRios.Heimdall.Domain.Enums;

namespace ArturRios.Heimdall.Domain.Entities;

/// <summary>
///     A logical tenant boundary that groups the owners, users, applications, and Google Users
///     belonging to a specific client system.
/// </summary>
public class Scope : Entity<long>
{
    /// <summary>
    ///     External identifier, generated on creation and used everywhere the scope is addressed
    ///     from outside the database (API paths, response bodies, token claims). The internal
    ///     <see cref="Entity{TKey}.Id" /> is never exposed to callers.
    /// </summary>
    public Guid PublicId { get; init; } = Guid.NewGuid();

    /// <summary>The longest <see cref="EmailSenderAddress" />, an email address's limit.</summary>
    public const int EmailSenderAddressMaxLength = 254;

    /// <summary>The longest <see cref="EmailSenderName" /> (FR-SR-16).</summary>
    public const int EmailSenderNameMaxLength = 64;

    /// <summary>Scope display name. Required, unique.</summary>
    [MaxLength(200)]
    public string Name { get; set; } = string.Empty;

    /// <summary>Optional description of the scope's purpose.</summary>
    [MaxLength(500)]
    public string? Description { get; set; }

    /// <summary>Logical deletion flag. Logically deleted scopes are excluded from default queries.</summary>
    public bool IsDeleted { get; set; }

    /// <summary>
    ///     Whether Google sign-up/sign-in is available for this scope. Defaults to <c>false</c>;
    ///     only the scope's owners or a System Admin may toggle it.
    /// </summary>
    public bool GoogleSignInEnabled { get; set; }

    /// <summary>
    ///     How the scope admits registrations (FR-RI-01, FR-SR-01): password sign-up and Google sign-up
    ///     alike. Defaults to <see cref="RegistrationModes.Closed" />; only the scope's owners or a System
    ///     Admin may set it (UC-62). Never <see cref="RegistrationModes.Closed" /> while
    ///     <see cref="GoogleSignInEnabled" /> is on, which a check constraint holds (FR-RI-03).
    /// </summary>
    public RegistrationModes RegistrationMode { get; set; }

    /// <summary>
    ///     The lawful basis this tenant processes its users' data on (see <c>LegalBases</c>), or
    ///     <c>null</c> to take the deployment default of contract performance.
    /// </summary>
    /// <remarks>
    ///     The scope is where this belongs because the scope is the tenant boundary, and in most
    ///     deployments the tenant organisation is the controller for the identities inside it (Data
    ///     Protection Document §3). One deployment-wide basis would assert something about every
    ///     tenant that only each tenant can know.
    /// </remarks>
    public int? DefaultLegalBasis { get; set; }

    /// <summary>
    ///     Where this tenant's own privacy notice is published, or <c>null</c> if it has none
    ///     distinct from Heimdall's.
    /// </summary>
    /// <remarks>
    ///     GDPR Art. 13 and LGPD Art. 9 oblige the controller to inform the data subject, and for a
    ///     scope's users that controller is the tenant. Carrying the URI here lets a client system
    ///     show the right notice at sign-up without hard-coding it.
    /// </remarks>
    [MaxLength(2048)]
    public string? PrivacyNoticeUri { get; set; }

    /// <summary>
    ///     Base link the verification token is appended to in the emails sent to this scope's
    ///     <c>User</c>s (sign-up confirmation and address verification), or <c>null</c> to use the
    ///     deployment-wide <c>HEIMDALL_EMAIL_VERIFICATION_URL</c>.
    /// </summary>
    /// <remarks>
    ///     A client system has its own screens for these steps, and its users' links must lead
    ///     there rather than to Heimdall's. Administrators have no scope and always take the global
    ///     link.
    /// </remarks>
    [MaxLength(2048)]
    public string? EmailVerificationUrl { get; set; }

    /// <summary>
    ///     Base link the reset token is appended to in the password-reset emails sent to this scope's
    ///     <c>User</c>s, or <c>null</c> to use the deployment-wide <c>HEIMDALL_PASSWORD_RESET_URL</c>.
    ///     Administrators have no scope and always take the global link.
    /// </summary>
    [MaxLength(2048)]
    public string? PasswordResetUrl { get; set; }

    /// <summary>
    ///     Base link the invitation code is appended to in this scope's invitation emails (FR-RI-14), or
    ///     <c>null</c> to use the deployment-wide <c>HEIMDALL_REGISTRATION_INVITATION_URL</c> (FR-SR-10).
    /// </summary>
    [MaxLength(2048)]
    public string? RegistrationInvitationUrl { get; set; }

    /// <summary>
    ///     The address this scope's users' emails go out from (FR-SR-16, FR-SR-17), one Hermes lists for Heimdall, or
    ///     <c>null</c> for Heimdall's own.
    /// </summary>
    [MaxLength(EmailSenderAddressMaxLength)]
    public string? EmailSenderAddress { get; set; }

    /// <summary>The display name of this scope's users' emails (FR-SR-16), or <c>null</c> for the configured one.</summary>
    [MaxLength(EmailSenderNameMaxLength)]
    public string? EmailSenderName { get; set; }

    /// <summary>
    ///     The customer account paying for it (internal Id), or <c>null</c> for an unbilled scope a System Admin
    ///     created (FR-BI-04). Its name is unique, without regard to case, within that account or among unbilled scopes.
    /// </summary>
    public long? CustomerAccountId { get; set; }

    public CustomerAccount? CustomerAccount { get; init; }

    /// <summary>Creation timestamp.</summary>
    public DateTime CreatedAt { get; init; }

    /// <summary>Last update timestamp.</summary>
    public DateTime UpdatedAt { get; set; }

    // Navigation properties

    /// <summary>Ownership join rows linking this scope to its owners (persons with the <c>ScopeAdmin</c> role).</summary>
    public ICollection<ScopeOwner> Owners { get; init; } = [];

    /// <summary>Membership join rows linking this scope to its users (persons with the <c>User</c> role).</summary>
    public ICollection<ScopeUser> Users { get; init; } = [];

    /// <summary>Applications contained in this scope.</summary>
    public ICollection<Application> Applications { get; init; } = [];

    /// <summary>Google Users contained in this scope.</summary>
    public ICollection<GoogleUser> GoogleUsers { get; init; } = [];

    /// <summary>Scope-specific permissions defined within this scope.</summary>
    public ICollection<ScopePermission> ScopePermissions { get; init; } = [];

    /// <summary>
    ///     Open to self-registration (UC-47, FR-RI-02): its mode is <see cref="RegistrationModes.OpenWithInvites" />
    ///     or <see cref="RegistrationModes.OpenWithoutInvites" />, as
    ///     <see cref="RegistrationModesExtensions.OpensSelfRegistration" /> says. An expression, so a query and
    ///     code holding a scope in memory ask exactly the same question; every scope response reports it as
    ///     <c>selfRegistrationEnabled</c>.
    /// </summary>
    public static Expression<Func<Scope, bool>> OpenToSelfRegistration { get; } = scope =>
        scope.RegistrationMode == RegistrationModes.OpenWithInvites ||
        scope.RegistrationMode == RegistrationModes.OpenWithoutInvites;

    /// <summary>The sender of this scope's users' emails (FR-SR-17), or <c>null</c> when it has chosen none.</summary>
    public EmailSender? EmailSender() =>
        EmailSenderAddress is null && EmailSenderName is null ? null : new EmailSender(EmailSenderAddress, EmailSenderName, PublicId);
}
