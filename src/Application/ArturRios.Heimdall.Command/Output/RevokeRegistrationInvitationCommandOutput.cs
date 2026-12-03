using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Output;

/// <summary>
///     Result of <see cref="Input.RevokeRegistrationInvitationCommand" /> (UC-66). Its <see cref="Id" /> is the
///     audit entry's target.
/// </summary>
public class RevokeRegistrationInvitationCommandOutput : CommandOutput
{
    /// <summary>The revoked invitation's public id.</summary>
    public Guid Id { get; init; }
}
