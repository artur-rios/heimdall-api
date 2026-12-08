using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Util.Test.Attributes;
using Moq;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for PersonAuthTokenService.BuildSubject's reading of a scope's account (AF-11j, ruling 14): a billed
// scope whose account was not loaded is a caller's mistake, and must not be read as a live scope.
public class PersonAuthTokenServiceTests
{
    private static readonly PersonAuthTokenService s_service = new(Mock.Of<IAuthTokenIssuer>());

    private static Scope Scope(long? customerAccountId, CustomerAccount? account = null) => new()
    {
        Id = 3,
        PublicId = Guid.NewGuid(),
        CustomerAccountId = customerAccountId,
        CustomerAccount = account
    };

    private static Person User(Scope scope) => new()
    {
        Id = 7,
        PublicId = Guid.NewGuid(),
        RoleId = (long)Roles.User,
        ScopeMembership = new ScopeUser { ScopeId = scope.Id, PersonId = 7, Scope = scope }
    };

    private static Person ScopeAdmin(Scope scope) => new()
    {
        Id = 8,
        PublicId = Guid.NewGuid(),
        RoleId = (long)Roles.ScopeAdmin,
        ScopeOwnerships = [new ScopeOwner { ScopeId = scope.Id, PersonId = 8, Scope = scope }]
    };

    [UnitFact]
    public void GivenAUserOfABilledScopeWhoseAccountWasNotLoaded_WhenBuilt_ThenItThrows()
    {
        var person = User(Scope(customerAccountId: 5));

        Assert.Throws<InvalidOperationException>(() => s_service.BuildSubject(person, out _));
    }

    [UnitFact]
    public void GivenAScopeAdminOwningABilledScopeWhoseAccountWasNotLoaded_WhenBuilt_ThenItThrows()
    {
        var person = ScopeAdmin(Scope(customerAccountId: 5));

        Assert.Throws<InvalidOperationException>(() => s_service.BuildSubject(person, out _));
    }

    [UnitFact]
    public void GivenAUserOfAnUnbilledScope_WhenBuilt_ThenEligible()
    {
        var person = User(Scope(customerAccountId: null));

        Assert.Equal(TokenEligibility.Eligible, s_service.BuildSubject(person, out var subject));
        Assert.NotNull(subject);
    }

    [UnitFact]
    public void GivenAUserOfABilledScopeWithItsAccountLoaded_WhenSuspended_ThenScopeSuspended()
    {
        var account = new CustomerAccount { Id = 5, Status = CustomerAccountStatuses.Suspended };
        var person = User(Scope(customerAccountId: 5, account));

        Assert.Equal(TokenEligibility.ScopeSuspended, s_service.BuildSubject(person, out _));
    }

    [UnitFact]
    public void GivenAnEligibilityNobodySet_WhenRead_ThenNotEligible() =>
        Assert.Equal(TokenEligibility.NotEligible, default(TokenEligibility));
}
