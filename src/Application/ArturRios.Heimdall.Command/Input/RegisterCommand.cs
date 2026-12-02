using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>
///     Intent to register a password <c>User</c> in a scope without an administrator: through UC-47's confirmation
///     link (FR-SR-03), or at once with an invitation code (UC-68, FR-RI-20). Anonymous: nothing here is bound from
///     a token. <see cref="ScopeId" /> is nullable so a body that omits it is refused by the validator instead of
///     binding <c>Guid.Empty</c>.
/// </summary>
public class RegisterCommand : BaseCommand
{
    public string Name { get; set; } = string.Empty;

    public string Email { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;

    public Guid? ScopeId { get; set; }

    /// <summary>
    ///     The code mailed to <see cref="Email" /> (UC-64), typed or taken from the link; any case, hyphens optional.
    ///     Absent or blank, the request is UC-47's.
    /// </summary>
    public string? InvitationCode { get; set; }
}
