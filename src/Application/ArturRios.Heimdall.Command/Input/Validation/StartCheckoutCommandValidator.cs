using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Shared.Messages;
using FluentValidation;

namespace ArturRios.Heimdall.Command.Input.Validation;

/// <summary>UC-76: a plan the system sells and a cycle it bills by, and nothing else from the caller.</summary>
public class StartCheckoutCommandValidator : AbstractValidator<StartCheckoutCommand>
{
    public StartCheckoutCommandValidator()
    {
        RuleFor(command => command.Plan)
            .Must(plan => plan is not null && Plan.SeededIds.ContainsKey(plan))
            .WithMessage(CustomerAccountMessages.PlanUnknown);

        RuleFor(command => command.Cycle)
            .Must(cycle => StartCheckoutCommand.ParseCycle(cycle) is not null)
            .WithMessage(CustomerAccountMessages.CycleUnknown);
    }
}
