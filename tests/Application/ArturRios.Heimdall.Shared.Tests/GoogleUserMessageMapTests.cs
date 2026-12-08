using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.Shared.Tests;

// Unit tests for GoogleUserMessageMap: it maps what the Google User actions (UC-27 to UC-29) answer, and nothing they
// can't.
public class GoogleUserMessageMapTests
{
    [UnitFact]
    public void GivenTheGoogleUserMap_WhenRead_ThenAppUnavailableIsNotInIt()
    {
        // AppUnavailable is answered by UC-25's Google sign-in, through AuthMessageMap; no Google User action returns it
        Assert.DoesNotContain(CustomerAccountMessages.AppUnavailable, GoogleUserMessageMap.StatusCodes.Keys);
    }

    [UnitFact]
    public void GivenTheGoogleUserMap_WhenRead_ThenASuspendedScopesRefusalIs402()
    {
        Assert.Equal(BillingStatusCodes.PaymentRequired,
            GoogleUserMessageMap.StatusCodes[CustomerAccountMessages.AccountSuspended]);
    }
}
