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

    public static TheoryData<string, bool> Holders() => new()
    {
        { "live", true },
        { "none", false },
        { "logically deleted", false },
        { "suspended for erasure", false },
        { "erasure blocked", true }
    };

    [UnitTheory]
    [MemberData(nameof(Holders))]
    public void GivenAHolder_WhenAskedIfLive_ThenExactlyWhenTheAccountIsNotFrozen(string holder, bool live)
    {
        // Given
        var person = holder == "none"
            ? null
            : new Person
            {
                IsDeleted = holder == "logically deleted",
                ErasureRequestedAt = holder is "suspended for erasure" or "erasure blocked" ? s_now : null,
                ErasureBlockedReason = holder == "erasure blocked" ? "An unbilled scope they alone own." : null
            };
        var account = new CustomerAccount { PersonId = person is null ? null : 7, Person = person };

        // When
        var hasLiveHolder = CustomerAccount.LiveHolder.Compile()(account);

        // Then — a billing email goes exactly where a grant may still be given (FR-BI-07)
        Assert.Equal(live, hasLiveHolder);
        Assert.Equal(!CustomerAccount.Frozen.Compile()(account), hasLiveHolder);
    }
}
