using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Time;
using FluentValidation;

namespace ArturRios.Heimdall.Command.Input.Validation;

/// <summary>UC-80: a person, and, if a free plan is asked for, a known plan and an end in the future.</summary>
public class OpenCustomerAccountCommandValidator : AbstractValidator<OpenCustomerAccountCommand>
{
    public OpenCustomerAccountCommandValidator()
    {
        RuleFor(command => command.PersonId)
            .NotEmpty()
            .WithMessage(CustomerAccountMessages.PersonRequired);

        // A plan is optional, but an end date is the end of a free plan, so it needs one.
        RuleFor(command => command.Plan)
            .Must(plan => plan is not null && Plan.SeededIds.ContainsKey(plan))
            .When(command => command.Plan is not null || command.Until is not null)
            .WithMessage(CustomerAccountMessages.PlanUnknown);

        RuleFor(command => command.Until)
            .Must(until => until is { } value && UtcInstant.Of(value) > DateTime.UtcNow)
            .When(command => command.Until is not null)
            .WithMessage(CustomerAccountMessages.UntilInPast);
    }
}
