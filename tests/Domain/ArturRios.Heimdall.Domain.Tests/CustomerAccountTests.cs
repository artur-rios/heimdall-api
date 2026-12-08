using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.Domain.Tests;

// When an account is in force (FR-BI-02): Active, on a plan, with a holder, and not on a free grant that has ended.
public class CustomerAccountTests
{
    private static readonly DateTime s_now = new(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);

    private static CustomerAccount Account(
        CustomerAccountStatuses status = CustomerAccountStatuses.Active, long? planId = 1, long? personId = 7,
        bool complimentary = false, DateTime? until = null) => new()
        {
            Status = status,
            PlanId = planId,
            PersonId = personId,
            IsComplimentary = complimentary,
            ComplimentaryUntil = until
        };

    [UnitFact]
    public void GivenNoPlan_WhenAsked_ThenNotInForceAndNoPlan()
    {
        var account = Account(CustomerAccountStatuses.NoPlan, planId: null);

        Assert.False(account.IsActiveAt(s_now));
        Assert.Equal(CustomerAccountStatuses.NoPlan, account.EffectiveStatusAt(s_now));
    }

    [UnitFact]
    public void GivenActiveOnAPlanNotComplimentary_WhenAsked_ThenInForce()
    {
        var account = Account();

        Assert.True(account.IsActiveAt(s_now));
        Assert.Equal(CustomerAccountStatuses.Active, account.EffectiveStatusAt(s_now));
    }

    [UnitFact]
    public void GivenAGrantUntilTomorrow_WhenAsked_ThenInForce()
    {
        var account = Account(complimentary: true, until: s_now.AddDays(1));

        Assert.True(account.IsActiveAt(s_now));
        Assert.Equal(CustomerAccountStatuses.Active, account.EffectiveStatusAt(s_now));
    }

    [UnitFact]
    public void GivenAGrantThatEndedYesterday_WhenAsked_ThenNotInForceAndPastDue()
    {
        var account = Account(complimentary: true, until: s_now.AddDays(-1));

        Assert.False(account.IsActiveAt(s_now));
        Assert.Equal(CustomerAccountStatuses.PastDue, account.EffectiveStatusAt(s_now));
    }

    [UnitFact]
    public void GivenAGrantEndingNow_WhenAsked_ThenNotInForce()
    {
        var account = Account(complimentary: true, until: s_now);

        Assert.False(account.IsActiveAt(s_now));
    }

    [UnitFact]
    public void GivenAGrantWithNoEnd_WhenAsked_ThenInForce()
    {
        var account = Account(complimentary: true, until: null);

        Assert.True(account.IsActiveAt(s_now));
    }

    [UnitFact]
    public void GivenAHolderlessActiveAccount_WhenAsked_ThenNotInForceAndNoPlan()
    {
        var account = Account(personId: null);

        Assert.False(account.IsActiveAt(s_now));
        Assert.Equal(CustomerAccountStatuses.NoPlan, account.EffectiveStatusAt(s_now));
    }

    [UnitFact]
    public void GivenActiveWithNoPlan_WhenAsked_ThenNotInForce()
    {
        var account = Account(planId: null);

        Assert.False(account.IsActiveAt(s_now));
        Assert.Equal(CustomerAccountStatuses.NoPlan, account.EffectiveStatusAt(s_now));
    }
}
