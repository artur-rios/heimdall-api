using System.Text.Json.Serialization;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>
///     Intent to set the base links a scope's verification and password-reset emails point at. Shaped
///     like <see cref="SetSelfRegistrationCommand" />: the scope comes from the route and the actor
///     from the token.
/// </summary>
/// <remarks>
///     This is its own command, not two more fields of <see cref="UpdateScopeCommand" />, because that
///     command replaces every field: a client that predates these links and does not send them would
///     erase them on its next update. Here the body is the whole state of the verification and
///     password-reset links, so each one a request omits, sends as <c>null</c> or leaves empty is cleared,
///     and the global setting applies to that email again. The invitation link came later, so it follows
///     the other rule (FR-SR-10): a body that omits it — an older client's — keeps the stored one, and only
///     an explicit <c>null</c> or empty value clears it.
/// </remarks>
public class SetScopeEmailLinksCommand : BaseCommand, IActorScoped
{
    [JsonIgnore]
    public Guid Id { get; set; }

    /// <summary>Base link for the scope's verification emails, or <c>null</c>/empty to clear it.</summary>
    public string? EmailVerificationUrl { get; init; }

    /// <summary>Base link for the scope's password-reset emails, or <c>null</c>/empty to clear it.</summary>
    public string? PasswordResetUrl { get; init; }

    /// <summary>
    ///     Base link for the scope's invitation emails (FR-RI-14), <c>null</c>/empty to clear it, or left out of
    ///     the body to keep the stored one. Setting it, to anything, marks it
    ///     <see cref="RegistrationInvitationUrlSpecified" />.
    /// </summary>
    public string? RegistrationInvitationUrl
    {
        get;
        init
        {
            field = value;
            RegistrationInvitationUrlSpecified = true;
        }
    }

    /// <summary>
    ///     Whether the body carried <see cref="RegistrationInvitationUrl" />. System.Text.Json calls a property's
    ///     setter only for a property present in the body, which is how an omitted link is told from a
    ///     <c>null</c> one.
    /// </summary>
    [JsonIgnore]
    public bool RegistrationInvitationUrlSpecified { get; private set; }

    /// <summary>
    ///     The address the scope's users' emails go out from (FR-SR-16), <c>null</c>/empty for Heimdall's own, or left
    ///     out of the body to keep the stored one.
    /// </summary>
    public string? SenderAddress
    {
        get;
        init
        {
            field = value;
            SenderAddressSpecified = true;
        }
    }

    /// <summary>Whether the body carried <see cref="SenderAddress" />, as <see cref="RegistrationInvitationUrlSpecified" />.</summary>
    [JsonIgnore]
    public bool SenderAddressSpecified { get; private set; }

    /// <summary>
    ///     The display name of the scope's users' emails (FR-SR-16), <c>null</c>/empty for Hermes' configured one, or
    ///     left out of the body to keep the stored one.
    /// </summary>
    public string? SenderName
    {
        get;
        init
        {
            field = value;
            SenderNameSpecified = true;
        }
    }

    /// <summary>Whether the body carried <see cref="SenderName" />, as <see cref="RegistrationInvitationUrlSpecified" />.</summary>
    [JsonIgnore]
    public bool SenderNameSpecified { get; private set; }

    [JsonIgnore]
    public Guid ActingPersonId { get; set; }

    [JsonIgnore]
    public int ActingRole { get; set; }
}
