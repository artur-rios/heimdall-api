using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>
///     Intent to register as a customer with a customer invitation code (UC-74, FR-BI-03): a <c>ScopeAdmin</c> holding a
///     customer account. Anonymous: nothing here is bound from a token, and the code is the whole of the caller's
///     authority.
/// </summary>
public class RegisterCustomerCommand : BaseCommand
{
    public string Name { get; set; } = string.Empty;

    public string Email { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;

    /// <summary>The code mailed to <see cref="Email" /> (UC-64), typed or taken from the link; any case, hyphens optional.</summary>
    public string? InvitationCode { get; set; }
}
