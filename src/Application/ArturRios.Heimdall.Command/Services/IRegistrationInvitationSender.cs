namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     Mails a registration invitation's code (UC-64, FR-RI-14), with a link carrying it when a link base is
///     configured. The concrete delivery is an infrastructure concern, as it is for
///     <see cref="IRegistrationLinkSender" />; the wording is <see cref="RegistrationInvitationText" />'s.
/// </summary>
/// <remarks>
///     The email is the only place the code ever appears (FR-RI-09). A failed delivery is logged and never fails
///     the send (AF-64j): the invitation is already stored, and the owner can send again once the cooldown
///     passes.
/// </remarks>
public interface IRegistrationInvitationSender
{
    Task SendAsync(RegistrationInvitationEmail email);
}
