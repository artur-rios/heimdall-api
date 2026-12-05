using ArturRios.Heimdall.Shared.Messages;
using FluentValidation;

namespace ArturRios.Heimdall.Command.Input.Validation;

/// <summary>UC-77: a plan the system sells and a cycle it bills by, and nothing else from the caller.</summary>
public class ChangePlanCommandValidator : AbstractValidator<ChangePlanCommand>
{
    public ChangePlanCommandValidator()
    {
        RuleFor(command => command.Plan)
            .Must(plan => BillingChoice.NormalisePlan(plan) is not null)
            .WithMessage(CustomerAccountMessages.PlanUnknown);

        RuleFor(command => command.Cycle)
            .Must(cycle => BillingChoice.ParseCycle(cycle) is not null)
            .WithMessage(CustomerAccountMessages.CycleUnknown);
    }
}
