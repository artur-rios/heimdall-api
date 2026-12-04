using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Input.Validation;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Util.Test.Attributes;
using FluentValidation.TestHelper;

namespace ArturRios.Heimdall.Command.Tests;

// The validators of UC-80 (opening an account) and UC-81 (granting a free plan).
public class CustomerAccountCommandValidatorTests
{
    private readonly OpenCustomerAccountCommandValidator _open = new();
    private readonly GrantComplimentaryPlanCommandValidator _grant = new();

    [UnitFact]
    public void GivenNoPerson_WhenOpening_ThenPersonRequired()
    {
        var result = _open.TestValidate(new OpenCustomerAccountCommand { Plan = "starter" });

        result.ShouldHaveValidationErrorFor(x => x.PersonId).WithErrorMessage(CustomerAccountMessages.PersonRequired);
    }

    [UnitFact]
    public void GivenNoPlan_WhenOpening_ThenItIsValid()
    {
        var result = _open.TestValidate(new OpenCustomerAccountCommand { PersonId = Guid.NewGuid() });

        result.ShouldNotHaveAnyValidationErrors();
    }

    [UnitTheory]
    [InlineData("starter")]
    [InlineData("Growth")]
    [InlineData("SCALE")]
    public void GivenAKnownPlan_WhenOpening_ThenItIsValid(string plan)
    {
        var result = _open.TestValidate(new OpenCustomerAccountCommand { PersonId = Guid.NewGuid(), Plan = plan });

        result.ShouldNotHaveAnyValidationErrors();
    }

    [UnitTheory]
    [InlineData("platinum")]
    [InlineData("")]
    public void GivenAnUnknownPlan_WhenOpening_ThenPlanUnknown(string plan)
    {
        var result = _open.TestValidate(new OpenCustomerAccountCommand { PersonId = Guid.NewGuid(), Plan = plan });

        result.ShouldHaveValidationErrorFor(x => x.Plan).WithErrorMessage(CustomerAccountMessages.PlanUnknown);
    }

    [UnitFact]
    public void GivenAnEndDateWithoutAPlan_WhenOpening_ThenPlanUnknown()
    {
        var result = _open.TestValidate(new OpenCustomerAccountCommand
        {
            PersonId = Guid.NewGuid(),
            Until = DateTime.UtcNow.AddDays(1)
        });

        result.ShouldHaveValidationErrorFor(x => x.Plan).WithErrorMessage(CustomerAccountMessages.PlanUnknown);
    }

    [UnitFact]
    public void GivenAPastEndDate_WhenOpening_ThenUntilInPast()
    {
        var result = _open.TestValidate(new OpenCustomerAccountCommand
        {
            PersonId = Guid.NewGuid(),
            Plan = "starter",
            Until = DateTime.UtcNow.AddMinutes(-1)
        });

        result.ShouldHaveValidationErrorFor(x => x.Until).WithErrorMessage(CustomerAccountMessages.UntilInPast);
    }

    [UnitFact]
    public void GivenAPlanAndAFutureEndDate_WhenGranting_ThenItIsValid()
    {
        var result = _grant.TestValidate(new GrantComplimentaryPlanCommand
        {
            AccountId = Guid.NewGuid(),
            Plan = "scale",
            Until = DateTime.UtcNow.AddMonths(1)
        });

        result.ShouldNotHaveAnyValidationErrors();
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("platinum")]
    public void GivenNoKnownPlan_WhenGranting_ThenPlanUnknown(string? plan)
    {
        var result = _grant.TestValidate(new GrantComplimentaryPlanCommand { AccountId = Guid.NewGuid(), Plan = plan });

        result.ShouldHaveValidationErrorFor(x => x.Plan).WithErrorMessage(CustomerAccountMessages.PlanUnknown);
    }

    [UnitFact]
    public void GivenAPastEndDate_WhenGranting_ThenUntilInPast()
    {
        var result = _grant.TestValidate(new GrantComplimentaryPlanCommand
        {
            AccountId = Guid.NewGuid(),
            Plan = "scale",
            Until = DateTime.UtcNow.AddDays(-1)
        });

        result.ShouldHaveValidationErrorFor(x => x.Until).WithErrorMessage(CustomerAccountMessages.UntilInPast);
    }
}
