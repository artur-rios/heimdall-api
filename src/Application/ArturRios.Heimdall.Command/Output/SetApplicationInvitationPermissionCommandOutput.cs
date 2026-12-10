using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Output;

/// <summary>The application's invitation permission as just set (UC-83).</summary>
public class SetApplicationInvitationPermissionCommandOutput : CommandOutput
{
    /// <summary>Public identifier of the application.</summary>
    public Guid Id { get; init; }

    /// <summary>Whether the application may now manage its scope's registration invitations with its own token.</summary>
    public bool CanSendRegistrationInvitations { get; init; }
}
