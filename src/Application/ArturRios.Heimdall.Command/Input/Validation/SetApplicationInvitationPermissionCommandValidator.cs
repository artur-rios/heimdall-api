using ArturRios.Heimdall.Shared.Messages;
using FluentValidation;

namespace ArturRios.Heimdall.Command.Input.Validation;

/// <summary>
///     Input validation for <see cref="SetApplicationInvitationPermissionCommand" /> (UC-83, AF-83a): the request
///     says which value to set. Whether the application exists and the actor may set it is the handler's.
/// </summary>
public class SetApplicationInvitationPermissionCommandValidator
    : AbstractValidator<SetApplicationInvitationPermissionCommand>
{
    public SetApplicationInvitationPermissionCommandValidator()
    {
        RuleFor(command => command.Enabled)
            .NotNull()
            .WithMessage(ApplicationMessages.EnabledRequired);
    }
}
