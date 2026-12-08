using ArturRios.Heimdall.Shared.Services;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.Shared.Tests;

// An access answer nobody set (an unset field, a mock's default, a missed branch) must refuse, never allow: the
// refusing member is each enum's zero value.
public class AccessDefaultsTests
{
    [UnitFact]
    public void GivenAScopeAccessNobodySet_WhenRead_ThenDenied() =>
        Assert.Equal(ScopeAccess.Denied, default(ScopeAccess));

    [UnitFact]
    public void GivenAnApplicationAccessNobodySet_WhenRead_ThenForbidden() =>
        Assert.Equal(ApplicationAccess.Forbidden, default(ApplicationAccess));
}
