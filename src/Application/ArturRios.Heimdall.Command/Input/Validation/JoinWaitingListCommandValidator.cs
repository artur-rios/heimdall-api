using ArturRios.Heimdall.Shared.Messages;
using FluentValidation;

namespace ArturRios.Heimdall.Command.Input.Validation;

/// <summary>
///     UC-70 (AF-70a): the person-email rules (<see cref="PersonFieldRules.IsPersonEmail" />), answered with one
///     message, since a visitor fixing a typo needs no more than that.
/// </summary>
public class JoinWaitingListCommandValidator : AbstractValidator<JoinWaitingListCommand>
{
    public JoinWaitingListCommandValidator()
    {
        RuleFor(command => command.Email)
            .Must(email => PersonFieldRules.IsPersonEmail(email?.Trim()))
            .WithMessage(WaitingListMessages.EmailInvalid);
    }
}
