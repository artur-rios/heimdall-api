using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using FluentValidation;

namespace ArturRios.Heimdall.Command.Input.Validation;

/// <summary>
///     Validation for <see cref="SetHeimdallRegistrationModeCommand" />: a mode is stated (AF-63a), and it is
///     <c>Closed</c> or <c>InviteOnly</c> (AF-63b, FR-RI-06). An open mode would let anyone become a System
///     Admin; the database's check constraint refuses it too, so it cannot be represented.
/// </summary>
public class SetHeimdallRegistrationModeCommandValidator : AbstractValidator<SetHeimdallRegistrationModeCommand>
{
    public SetHeimdallRegistrationModeCommandValidator()
    {
        RuleFor(command => command.Mode)
            .Cascade(CascadeMode.Stop)
            .NotNull()
            .WithMessage(ScopeMessages.RegistrationModeRequired)
            .IsInEnum()
            .WithMessage(ScopeMessages.RegistrationModeRequired)
            .Must(mode => mode is RegistrationModes.Closed or RegistrationModes.InviteOnly)
            .WithMessage(RegistrationInvitationMessages.HeimdallModeNotAllowed);
    }
}
