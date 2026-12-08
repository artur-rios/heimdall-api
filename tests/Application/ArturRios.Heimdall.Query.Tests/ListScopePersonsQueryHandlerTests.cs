using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Query.Handlers;
using ArturRios.Heimdall.Query.Input;
using ArturRios.Heimdall.Query.Input.Validation;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using Moq;

namespace ArturRios.Heimdall.Query.Tests;

// Unit tests for ListScopePersonsQueryHandler (UC-07, FR-PE-04/FR-PE-08): the scope's Users only,
// paginated and filterable, gated by scope ownership. Covers the main flow, a missing or logically
// deleted scope (AF-07a), a non-owning actor (AF-07b), and the include-deleted behavior.
public class ListScopePersonsQueryHandlerTests
{
    private static Scope Scope(long id, bool isDeleted = false) =>
        new() { Id = id, PublicId = Guid.NewGuid(), Name = $"scope-{id}", IsDeleted = isDeleted };

    private static Person User(long id, Scope scope, string name, string email, bool isDeleted = false) => new()
    {
        Id = id,
        PublicId = Guid.NewGuid(),
        Name = name,
        Email = email,
        RoleId = (long)Roles.User,
        IsDeleted = isDeleted,
        ScopeId = scope.Id,
        ScopeMembership = new ScopeUser { ScopeId = scope.Id, Scope = scope }
    };

    private static Person Owner(long id, Scope scope) => new()
    {
        Id = id,
        PublicId = Guid.NewGuid(),
        Name = $"owner-{id}",
        Email = $"owner-{id}@test.local",
        RoleId = (long)Roles.ScopeAdmin,
        ScopeOwnerships = [new ScopeOwner { ScopeId = scope.Id, Scope = scope }]
    };

    private static IScopeOwnershipChecker Ownership(bool allowed)
    {
        var checker = new Mock<IScopeOwnershipChecker>();
        checker
            .Setup(x => x.CheckAsync(It.IsAny<int>(), It.IsAny<Guid>(), It.IsAny<long>(), It.IsAny<ScopeIntents>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(allowed ? ScopeAccess.Allowed : ScopeAccess.Denied);

        return checker.Object;
    }

    private static async Task<AsyncFakeRepository<Scope, long>> ScopesWith(params Scope[] scopes)
    {
        var repository = new AsyncFakeRepository<Scope, long>();

        foreach (var scope in scopes)
        {
            await repository.CreateAsync(scope);
        }

        return repository;
    }

    private static async Task<AsyncFakeRepository<Person, long>> PersonsWith(params Person[] persons)
    {
        var repository = new AsyncFakeRepository<Person, long>();

        foreach (var person in persons)
        {
            await repository.CreateAsync(person);
        }

        return repository;
    }

    private static ListScopePersonsQuery QueryFor(Scope scope) => new()
    {
        ScopeId = scope.PublicId,
        PageNumber = 1,
        PageSize = 10,
        ActingPersonId = Guid.NewGuid(),
        ActingRole = (int)Roles.SystemAdmin
    };

    [UnitFact]
    public async Task GivenAUserRecordedAsOwningAnotherScope_WhenAScopeAdminLists_ThenNoOwnershipIsReturned()
    {
        // Given a User whose data says they own a scope the actor does not (FR-PE-19). Nothing in
        // the API makes a User an owner (FR-SC-08); the projection is trimmed whatever the data holds.
        var scope = Scope(1);
        var elsewhere = Scope(2);
        var actor = Owner(10, scope);
        var member = User(11, scope, "Ana", "ana@test.local");
        member.ScopeOwnerships = [new ScopeOwner { ScopeId = elsewhere.Id, Scope = elsewhere }];
        var scopes = await ScopesWith(scope, elsewhere);
        var persons = await PersonsWith(actor, member);
        var handler = new ListScopePersonsQueryHandler(scopes, persons, Ownership(allowed: true), new ListScopePersonsQueryValidator());
        var query = QueryFor(scope);
        query.ActingPersonId = actor.PublicId;
        query.ActingRole = (int)Roles.ScopeAdmin;

        // When
        var output = await handler.HandleAsync(query);

        // Then
        Assert.True(output.Success);
        Assert.Empty(Assert.Single(output.Data!).OwnedScopeIds);
    }

    [UnitFact]
    public async Task GivenAUserRecordedAsOwningAnotherScope_WhenASystemAdminLists_ThenTheOwnershipIsReturned()
    {
        // Given
        var scope = Scope(1);
        var elsewhere = Scope(2);
        var member = User(11, scope, "Ana", "ana@test.local");
        member.ScopeOwnerships = [new ScopeOwner { ScopeId = elsewhere.Id, Scope = elsewhere }];
        var scopes = await ScopesWith(scope, elsewhere);
        var persons = await PersonsWith(member);
        var handler = new ListScopePersonsQueryHandler(scopes, persons, Ownership(allowed: true), new ListScopePersonsQueryValidator());

        // When
        var output = await handler.HandleAsync(QueryFor(scope));

        // Then
        Assert.True(output.Success);
        Assert.Equal([elsewhere.PublicId], Assert.Single(output.Data!).OwnedScopeIds);
    }

    [UnitFact]
    public async Task GivenScopeWithUsers_WhenHandlingListScopePersons_ThenOnlyItsUsersAreReturned()
    {
        // Given a scope with two Users, an owner, and a User of another scope
        var scope = Scope(1);
        var otherScope = Scope(2);
        var member = User(10, scope, "Ana", "ana@test.local");
        var otherMember = User(11, scope, "Bruno", "bruno@test.local");
        var owner = Owner(12, scope);
        var outsider = User(13, otherScope, "Carla", "carla@test.local");
        var scopes = await ScopesWith(scope, otherScope);
        var persons = await PersonsWith(member, otherMember, owner, outsider);
        var handler = new ListScopePersonsQueryHandler(scopes, persons, Ownership(allowed: true), new ListScopePersonsQueryValidator());

        // When
        var output = await handler.HandleAsync(QueryFor(scope));

        // Then
        Assert.True(output.Success);
        Assert.Equal(2, output.TotalItems);
        Assert.Equal([member.PublicId, otherMember.PublicId], output.Data!.Select(x => x.Id));
        Assert.Contains(PersonMessages.PersonsRetrievedSuccessfully, output.Messages);
    }

    [UnitFact]
    public async Task GivenUnknownScope_WhenHandlingListScopePersons_ThenReturnsScopeNotFound()
    {
        // Given an empty scope store (AF-07a)
        var scopes = await ScopesWith();
        var persons = await PersonsWith();
        var handler = new ListScopePersonsQueryHandler(scopes, persons, Ownership(allowed: true), new ListScopePersonsQueryValidator());

        // When
        var output = await handler.HandleAsync(new ListScopePersonsQuery
        {
            ScopeId = Guid.NewGuid(),
            PageNumber = 1,
            PageSize = 10,
            ActingPersonId = Guid.NewGuid(),
            ActingRole = (int)Roles.SystemAdmin
        });

        // Then
        Assert.False(output.Success);
        Assert.Contains(PersonMessages.ScopeNotFound, output.Errors);
    }

    [UnitFact]
    public async Task GivenDeletedScope_WhenHandlingListScopePersons_ThenReturnsScopeNotFound()
    {
        // Given a logically deleted scope (AF-07a)
        var scope = Scope(1, isDeleted: true);
        var scopes = await ScopesWith(scope);
        var persons = await PersonsWith();
        var handler = new ListScopePersonsQueryHandler(scopes, persons, Ownership(allowed: true), new ListScopePersonsQueryValidator());

        // When
        var output = await handler.HandleAsync(QueryFor(scope));

        // Then
        Assert.False(output.Success);
        Assert.Contains(PersonMessages.ScopeNotFound, output.Errors);
    }

    [UnitFact]
    public async Task GivenActorNotOwningScope_WhenHandlingListScopePersons_ThenReturnsNotScopeOwner()
    {
        // Given an actor the ownership checker rejects (AF-07b)
        var scope = Scope(1);
        var scopes = await ScopesWith(scope);
        var persons = await PersonsWith(User(10, scope, "Ana", "ana@test.local"));
        var handler = new ListScopePersonsQueryHandler(scopes, persons, Ownership(allowed: false), new ListScopePersonsQueryValidator());

        // When
        var output = await handler.HandleAsync(QueryFor(scope));

        // Then
        Assert.False(output.Success);
        Assert.Contains(PersonMessages.NotScopeOwner, output.Errors);
    }

    [UnitFact]
    public async Task GivenDeletedUserAndIncludeDeletedFalse_WhenHandlingListScopePersons_ThenUserIsExcluded()
    {
        // Given one active and one logically deleted User (FR-PE-08)
        var scope = Scope(1);
        var active = User(10, scope, "Ana", "ana@test.local");
        var deleted = User(11, scope, "Bruno", "bruno@test.local", isDeleted: true);
        var scopes = await ScopesWith(scope);
        var persons = await PersonsWith(active, deleted);
        var handler = new ListScopePersonsQueryHandler(scopes, persons, Ownership(allowed: true), new ListScopePersonsQueryValidator());

        // When
        var output = await handler.HandleAsync(QueryFor(scope));

        // Then
        Assert.Equal(1, output.TotalItems);
        Assert.Equal(active.PublicId, Assert.Single(output.Data!).Id);
    }

    [UnitFact]
    public async Task GivenDeletedUserAndIncludeDeletedTrue_WhenHandlingListScopePersons_ThenUserIsIncluded()
    {
        // Given one active and one logically deleted User (FR-PE-08)
        var scope = Scope(1);
        var active = User(10, scope, "Ana", "ana@test.local");
        var deleted = User(11, scope, "Bruno", "bruno@test.local", isDeleted: true);
        var scopes = await ScopesWith(scope);
        var persons = await PersonsWith(active, deleted);
        var handler = new ListScopePersonsQueryHandler(scopes, persons, Ownership(allowed: true), new ListScopePersonsQueryValidator());
        var query = QueryFor(scope);
        query.IncludeDeleted = true;

        // When
        var output = await handler.HandleAsync(query);

        // Then
        Assert.Equal(2, output.TotalItems);
    }

    [UnitFact]
    public async Task GivenNameFilter_WhenHandlingListScopePersons_ThenOnlyMatchingUsersAreReturned()
    {
        // Given two Users with different names; the filter is case-insensitive
        var scope = Scope(1);
        var ana = User(10, scope, "Ana", "ana@test.local");
        var bruno = User(11, scope, "Bruno", "bruno@test.local");
        var scopes = await ScopesWith(scope);
        var persons = await PersonsWith(ana, bruno);
        var handler = new ListScopePersonsQueryHandler(scopes, persons, Ownership(allowed: true), new ListScopePersonsQueryValidator());
        var query = QueryFor(scope);
        query.Name = "an";

        // When
        var output = await handler.HandleAsync(query);

        // Then
        Assert.Equal(1, output.TotalItems);
        Assert.Equal(ana.PublicId, Assert.Single(output.Data!).Id);
    }

    [UnitFact]
    public async Task GivenEmailFilter_WhenHandlingListScopePersons_ThenOnlyMatchingUsersAreReturned()
    {
        // Given two Users with different emails; the filter is case-insensitive
        var scope = Scope(1);
        var ana = User(10, scope, "Ana", "ana@test.local");
        var bruno = User(11, scope, "Bruno", "bruno@test.local");
        var scopes = await ScopesWith(scope);
        var persons = await PersonsWith(ana, bruno);
        var handler = new ListScopePersonsQueryHandler(scopes, persons, Ownership(allowed: true), new ListScopePersonsQueryValidator());
        var query = QueryFor(scope);
        query.Email = "BRUNO@";

        // When
        var output = await handler.HandleAsync(query);

        // Then
        Assert.Equal(1, output.TotalItems);
        Assert.Equal(bruno.PublicId, Assert.Single(output.Data!).Id);
    }

    [UnitFact]
    public async Task GivenUsersWithDifferentTwoFactorStates_WhenHandlingListScopePersons_ThenEachReportsItsOwnState()
    {
        // Given an active, a pending, and an unconfigured User in the same scope
        var scope = Scope(1);
        var active = User(10, scope, "Ana", "ana@test.local");
        active.TwoFactorAuth = new TwoFactorAuth { PersonId = active.Id, IsActive = true, AppEnabled = true };
        var pending = User(11, scope, "Bruno", "bruno@test.local");
        pending.TwoFactorAuth = new TwoFactorAuth { PersonId = pending.Id, IsActive = false, AppEnabled = true };
        var none = User(12, scope, "Carla", "carla@test.local");
        var scopes = await ScopesWith(scope);
        var persons = await PersonsWith(active, pending, none);
        var handler = new ListScopePersonsQueryHandler(scopes, persons, Ownership(allowed: true), new ListScopePersonsQueryValidator());

        // When
        var output = await handler.HandleAsync(QueryFor(scope));

        // Then
        Assert.Equal(3, output.TotalItems);
        var byId = output.Data!.ToDictionary(x => x.Id);
        Assert.True(byId[active.PublicId].TwoFactorEnabled);
        Assert.False(byId[pending.PublicId].TwoFactorEnabled);
        Assert.False(byId[none.PublicId].TwoFactorEnabled);
    }
}
