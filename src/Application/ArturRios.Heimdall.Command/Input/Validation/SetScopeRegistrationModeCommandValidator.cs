using ArturRios.Heimdall.Shared.Messages;
using FluentValidation;

namespace ArturRios.Heimdall.Command.Input.Validation;

/// <summary>
///     Shape validation for <see cref="SetScopeRegistrationModeCommand" /> (AF-62a): a mode is stated, and a
///     number sent in its place names one of the four.
/// </summary>
public class SetScopeRegistrationModeCommandValidator : AbstractValidator<SetScopeRegistrationModeCommand>
{
    public SetScopeRegistrationModeCommandValidator()
    {
        RuleFor(command => command.Mode)
            .Cascade(CascadeMode.Stop)
            .NotNull()
            .WithMessage(ScopeMessages.RegistrationModeRequired)
            .IsInEnum()
            .WithMessage(ScopeMessages.RegistrationModeRequired);
    }
}
