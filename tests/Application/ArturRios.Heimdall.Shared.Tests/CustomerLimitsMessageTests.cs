using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.Shared.Tests;

// What a scope's owner or a System Admin is told for each limit refusal (FR-BI-05, FR-BI-06), and that every one
// is a 403 in the account messages' map.
public class CustomerLimitsMessageTests
{
    [UnitFact]
    public void GivenEachRefusal_WhenMappedForAnOwner_ThenItsMessage()
    {
        Assert.Null(CustomerLimits.OwnerMessage(LimitRefusal.None));
        Assert.Equal("Your account has no active plan.", CustomerLimits.OwnerMessage(LimitRefusal.NotActive));
        Assert.Equal("Your plan's user limit is reached.", CustomerLimits.OwnerMessage(LimitRefusal.UserLimitReached));
        Assert.Equal("Your plan's scope limit is reached.", CustomerLimits.OwnerMessage(LimitRefusal.ScopeLimitReached));
    }

    [UnitFact]
    public void GivenTheOwnerMessages_WhenLookedUp_Then403()
    {
        Assert.Equal(403, CustomerAccountMessageMap.StatusCodes[CustomerAccountMessages.AccountNotActive]);
        Assert.Equal(403, CustomerAccountMessageMap.StatusCodes[CustomerAccountMessages.UserLimitReached]);
        Assert.Equal(403, CustomerAccountMessageMap.StatusCodes[CustomerAccountMessages.ScopeLimitReached]);
        Assert.Equal(409, CustomerAccountMessageMap.StatusCodes[CustomerAccountMessages.PayerCannotBeRemoved]);
    }

    [UnitFact]
    public void GivenTheAnonymousRefusal_WhenLookedUp_ThenItsCopyAnd403()
    {
        Assert.Equal("This app isn't accepting new accounts right now.", AuthMessages.ScopeNotAcceptingAccounts);
        Assert.Equal(403, AuthMessageMap.StatusCodes[AuthMessages.ScopeNotAcceptingAccounts]);
    }

    [UnitFact]
    public void GivenTheSuspendedMessages_WhenLookedUp_Then402InThePersonAndScopeMaps()
    {
        Assert.Equal("This account is suspended.", CustomerAccountMessages.AccountSuspended);
        Assert.Equal("This app isn't available right now.", CustomerAccountMessages.AppUnavailable);
        Assert.Equal(402, PersonMessageMap.StatusCodes[CustomerAccountMessages.AccountSuspended]);
        Assert.Equal(402, PersonMessageMap.StatusCodes[CustomerAccountMessages.AppUnavailable]);
        Assert.Equal(402, ScopeMessageMap.StatusCodes[CustomerAccountMessages.AccountSuspended]);
        Assert.Equal(402, ScopeMessageMap.StatusCodes[CustomerAccountMessages.AppUnavailable]);
    }
}
