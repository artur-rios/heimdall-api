using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Time;
using FluentValidation;

namespace ArturRios.Heimdall.Command.Input.Validation;

/// <summary>UC-80: a known plan, and an end in the future if there is one.</summary>
public class GrantComplimentaryPlanCommandValidator : AbstractValidator<GrantComplimentaryPlanCommand>
{
    public GrantComplimentaryPlanCommandValidator()
    {
        RuleFor(command => command.Plan)
            .Must(plan => plan is not null && Plan.SeededIds.ContainsKey(plan))
            .WithMessage(CustomerAccountMessages.PlanUnknown);

        RuleFor(command => command.Until)
            .Must(until => until is { } value && UtcInstant.Of(value) > DateTime.UtcNow)
            .When(command => command.Until is not null)
            .WithMessage(CustomerAccountMessages.UntilInPast);
    }
}
