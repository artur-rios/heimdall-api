using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;

namespace ArturRios.Heimdall.Shared.Tests;

// Unit tests for ScopeOwnershipChecker (UC-06 AF-06e / UC-07 AF-07b authorization, ruling 11): a System
// Admin always may act; any other actor must own the target scope (a SCOPE_OWNER row links their person
// id to it); and a scope billed to a suspended account refuses everyone but its holder reading or deleting.
public class ScopeOwnershipCheckerTests
{
    private const long ScopeId = 1;
    private const long HolderId = 10;
    private const long CoOwnerId = 11;

    private static Person Owner(long id, Scope scope, bool isDeleted = false) => new()
    {
        Id = id,
        RoleId = (long)Roles.ScopeAdmin,
        IsDeleted = isDeleted,
        ScopeOwnerships = [new ScopeOwner { ScopeId = scope.Id, PersonId = id, Scope = scope }]
    };

    private static Scope ScopeBilledTo(CustomerAccountStatuses? status) => new()
    {
        Id = ScopeId,
        CustomerAccount = status is null
            ? null
            : new CustomerAccount { Id = 5, PersonId = HolderId, Status = status.Value }
    };

    private static async Task<(ScopeOwnershipChecker Checker, Person Holder, Person CoOwner)> ArrangeAsync(
        CustomerAccountStatuses? status)
    {
        var scope = ScopeBilledTo(status);
        var persons = new AsyncFakeRepository<Person, long>();
        var holder = Owner(HolderId, scope);
        var coOwner = Owner(CoOwnerId, scope);
        await persons.CreateAsync(holder);
        await persons.CreateAsync(coOwner);

        // The store assigns the ids, so the account names its holder once the holder has one.
        if (scope.CustomerAccount is { } account)
        {
            account.PersonId = holder.Id;
        }

        return (new ScopeOwnershipChecker(persons), holder, coOwner);
    }

    [UnitFact]
    public async Task GivenASystemAdmin_WhenChangingASuspendedScope_ThenAllowed()
    {
        var (checker, _, _) = await ArrangeAsync(CustomerAccountStatuses.Suspended);

        var access = await checker.CheckAsync(
            (int)Roles.SystemAdmin, Guid.NewGuid(), ScopeId, ScopeIntents.Change);

        Assert.Equal(ScopeAccess.Allowed, access);
    }

    [UnitTheory]
    [InlineData(ScopeIntents.Read)]
    [InlineData(ScopeIntents.Delete)]
    public async Task GivenTheHolder_WhenReadingOrDeletingInASuspendedScope_ThenAllowed(ScopeIntents intent)
    {
        var (checker, holder, _) = await ArrangeAsync(CustomerAccountStatuses.Suspended);

        var access = await checker.CheckAsync((int)Roles.ScopeAdmin, holder.PublicId, ScopeId, intent);

        Assert.Equal(ScopeAccess.Allowed, access);
    }

    [UnitFact]
    public async Task GivenTheHolder_WhenChangingASuspendedScope_ThenSuspended()
    {
        var (checker, holder, _) = await ArrangeAsync(CustomerAccountStatuses.Suspended);

        var access = await checker.CheckAsync(
            (int)Roles.ScopeAdmin, holder.PublicId, ScopeId, ScopeIntents.Change);

        Assert.Equal(ScopeAccess.Suspended, access);
    }

    [UnitTheory]
    [InlineData(ScopeIntents.Change)]
    [InlineData(ScopeIntents.Delete)]
    public async Task GivenACoOwner_WhenChangingOrDeletingInASuspendedScope_ThenSuspended(ScopeIntents intent)
    {
        var (checker, _, coOwner) = await ArrangeAsync(CustomerAccountStatuses.Suspended);

        var access = await checker.CheckAsync((int)Roles.ScopeAdmin, coOwner.PublicId, ScopeId, intent);

        Assert.Equal(ScopeAccess.Suspended, access);
    }

    [UnitFact]
    public async Task GivenACoOwner_WhenReadingASuspendedScope_ThenSuspended()
    {
        var (checker, _, coOwner) = await ArrangeAsync(CustomerAccountStatuses.Suspended);

        var access = await checker.CheckAsync(
            (int)Roles.ScopeAdmin, coOwner.PublicId, ScopeId, ScopeIntents.Read);

        Assert.Equal(ScopeAccess.Suspended, access);
    }

    [UnitFact]
    public async Task GivenAnOwner_WhenChangingAPastDueAccountsScope_ThenAllowed()
    {
        var (checker, holder, coOwner) = await ArrangeAsync(CustomerAccountStatuses.PastDue);

        Assert.Equal(ScopeAccess.Allowed,
            await checker.CheckAsync((int)Roles.ScopeAdmin, holder.PublicId, ScopeId, ScopeIntents.Change));
        Assert.Equal(ScopeAccess.Allowed,
            await checker.CheckAsync((int)Roles.ScopeAdmin, coOwner.PublicId, ScopeId, ScopeIntents.Change));
    }

    [UnitFact]
    public async Task GivenAnOwner_WhenChangingAnUnbilledScope_ThenAllowed()
    {
        var (checker, holder, _) = await ArrangeAsync(null);

        var access = await checker.CheckAsync(
            (int)Roles.ScopeAdmin, holder.PublicId, ScopeId, ScopeIntents.Change);

        Assert.Equal(ScopeAccess.Allowed, access);
    }

    [UnitTheory]
    [InlineData(ScopeIntents.Read)]
    [InlineData(ScopeIntents.Change)]
    [InlineData(ScopeIntents.Delete)]
    public async Task GivenANonOwner_WhenAnyIntent_ThenDenied(ScopeIntents intent)
    {
        var persons = new AsyncFakeRepository<Person, long>();
        var stranger = new Person { Id = 99, RoleId = (long)Roles.ScopeAdmin };
        await persons.CreateAsync(stranger);

        var access = await new ScopeOwnershipChecker(persons)
            .CheckAsync((int)Roles.ScopeAdmin, stranger.PublicId, ScopeId, intent);

        Assert.Equal(ScopeAccess.Denied, access);
    }

    [UnitFact]
    public async Task GivenLogicallyDeletedScopeAdmin_WhenChecking_ThenDenied()
    {
        // A deleted person who still has a SCOPE_OWNER row can no longer authenticate (UC-11 AF-11c), so
        // a token issued before their deletion must not keep working.
        var persons = new AsyncFakeRepository<Person, long>();
        var actor = Owner(HolderId, ScopeBilledTo(null), isDeleted: true);
        await persons.CreateAsync(actor);

        var access = await new ScopeOwnershipChecker(persons)
            .CheckAsync((int)Roles.ScopeAdmin, actor.PublicId, ScopeId, ScopeIntents.Read);

        Assert.Equal(ScopeAccess.Denied, access);
    }
}
