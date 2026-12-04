using ArturRios.Heimdall.Shared.Messages;
using FluentValidation;

namespace ArturRios.Heimdall.Command.Input.Validation;

public class MoveScopeToCustomerAccountCommandValidator : AbstractValidator<MoveScopeToCustomerAccountCommand>
{
    public MoveScopeToCustomerAccountCommandValidator()
    {
        RuleFor(command => command.AccountId)
            .NotEmpty()
            .WithMessage(CustomerAccountMessages.AccountRequired);
    }
}
