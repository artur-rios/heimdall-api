using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.Shared.Tests;

// Unit tests for ScopeAccessRule (ruling 11): what an owner of a scope may do there, by its account's status,
// whether they hold that account, and what they mean to do. A suspended account's scope refuses everyone but its
// holder reading or deleting; a scope of any other status, or unbilled, refuses no owner.
public class ScopeAccessRuleTests
{
    public static TheoryData<CustomerAccountStatuses?, bool, ScopeIntents, ScopeAccess> TruthTable()
    {
        var table = new TheoryData<CustomerAccountStatuses?, bool, ScopeIntents, ScopeAccess>
        {
            { CustomerAccountStatuses.Suspended, true, ScopeIntents.Read, ScopeAccess.Allowed },
            { CustomerAccountStatuses.Suspended, true, ScopeIntents.Delete, ScopeAccess.Allowed },
            { CustomerAccountStatuses.Suspended, true, ScopeIntents.Change, ScopeAccess.Suspended },
            { CustomerAccountStatuses.Suspended, false, ScopeIntents.Read, ScopeAccess.Suspended },
            { CustomerAccountStatuses.Suspended, false, ScopeIntents.Delete, ScopeAccess.Suspended },
            { CustomerAccountStatuses.Suspended, false, ScopeIntents.Change, ScopeAccess.Suspended }
        };

        CustomerAccountStatuses?[] others =
            [null, CustomerAccountStatuses.NoPlan, CustomerAccountStatuses.Active, CustomerAccountStatuses.PastDue];

        foreach (var status in others)
        {
            foreach (var isHolder in new[] { true, false })
            {
                foreach (var intent in Enum.GetValues<ScopeIntents>())
                {
                    table.Add(status, isHolder, intent, ScopeAccess.Allowed);
                }
            }
        }

        return table;
    }

    [UnitTheory]
    [MemberData(nameof(TruthTable))]
    public void GivenAnOwner_WhenTheRuleDecides_ThenRulingElevenAnswers(
        CustomerAccountStatuses? status, bool isHolder, ScopeIntents intent, ScopeAccess expected)
    {
        Assert.Equal(expected, ScopeAccessRule.Decide(status, isHolder, intent));
    }
}
