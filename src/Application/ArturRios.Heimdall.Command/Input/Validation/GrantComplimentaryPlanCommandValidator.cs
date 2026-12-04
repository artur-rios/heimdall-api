using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Shared.Messages;
using FluentValidation;

namespace ArturRios.Heimdall.Command.Input.Validation;

/// <summary>UC-81: a known plan, and an end in the future if there is one.</summary>
public class GrantComplimentaryPlanCommandValidator : AbstractValidator<GrantComplimentaryPlanCommand>
{
    public GrantComplimentaryPlanCommandValidator()
    {
        RuleFor(command => command.Plan)
            .Must(plan => plan is not null && Plan.SeededIds.ContainsKey(plan))
            .WithMessage(CustomerAccountMessages.PlanUnknown);

        RuleFor(command => command.Until)
            .Must(until => until > DateTime.UtcNow)
            .When(command => command.Until is not null)
            .WithMessage(CustomerAccountMessages.UntilInPast);
    }
}
