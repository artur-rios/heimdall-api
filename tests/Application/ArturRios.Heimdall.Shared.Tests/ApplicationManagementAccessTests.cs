using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using Application = ArturRios.Heimdall.Domain.Entities.Application;

namespace ArturRios.Heimdall.Shared.Tests;

// Unit tests for ApplicationManagementAccess (UC-53…UC-55): the rule UC-17/UC-18 already apply to an
// application — a System Admin manages any; a Scope Admin only one they own and whose scope they
// still own — with "not found" (missing, in another scope, logically deleted, or its scope logically
// deleted) answered before authorization so both outcomes stay observable.
public class ApplicationManagementAccessTests
{
    private static async Task<(AsyncFakeRepository<Application, long> Applications, Application Application, Person Owner, Scope Scope)>
        SeedAsync(bool applicationDeleted = false, bool scopeDeleted = false, bool ownerStillOwnsScope = true,
        CustomerAccount? account = null)
    {
        var scope = new Scope
        {
            Id = 1,
            PublicId = Guid.NewGuid(),
            Name = "Acme",
            IsDeleted = scopeDeleted,
            CustomerAccount = account
        };
        var owner = new Person
        {
            Id = 1,
            PublicId = Guid.NewGuid(),
            Name = "Owner",
            Email = "owner@test.local",
            RoleId = (long)Roles.ScopeAdmin,
            ScopeOwnerships = ownerStillOwnsScope ? [new ScopeOwner { ScopeId = scope.Id, Scope = scope }] : []
        };
        var application = new Application
        {
            Id = 1,
            PublicId = Guid.NewGuid(),
            Name = "Billing Service",
            IsDeleted = applicationDeleted,
            ScopeId = scope.Id,
            Scope = scope,
            OwnerId = owner.Id,
            Owner = owner
        };
        var applications = new AsyncFakeRepository<Application, long>();
        await applications.CreateAsync(application);

        return (applications, application, owner, scope);
    }

    [UnitFact]
    public async Task GivenASystemAdmin_WhenResolving_ThenAccessIsGranted()
    {
        // Given
        var (applications, application, _, scope) = await SeedAsync();

        // When
        var result = await ApplicationManagementAccess.ResolveAsync(
            applications.Query(), scope.PublicId, application.PublicId, (int)Roles.SystemAdmin, Guid.NewGuid(), ScopeIntents.Change);

        // Then
        Assert.Equal(ApplicationAccess.Granted, result.Access);
        Assert.Same(application, result.Application);
    }

    [UnitFact]
    public async Task GivenTheOwningScopeAdmin_WhenResolving_ThenAccessIsGranted()
    {
        // Given
        var (applications, application, owner, scope) = await SeedAsync();

        // When
        var result = await ApplicationManagementAccess.ResolveAsync(
            applications.Query(), scope.PublicId, application.PublicId, (int)Roles.ScopeAdmin, owner.PublicId, ScopeIntents.Change);

        // Then
        Assert.Equal(ApplicationAccess.Granted, result.Access);
    }

    [UnitFact]
    public async Task GivenAnotherScopeAdmin_WhenResolving_ThenAccessIsForbidden()
    {
        // Given — owning the scope is not owning the application
        var (applications, application, _, scope) = await SeedAsync();

        // When
        var result = await ApplicationManagementAccess.ResolveAsync(
            applications.Query(), scope.PublicId, application.PublicId, (int)Roles.ScopeAdmin, Guid.NewGuid(), ScopeIntents.Change);

        // Then
        Assert.Equal(ApplicationAccess.Forbidden, result.Access);
        Assert.Null(result.Application);
    }

    [UnitFact]
    public async Task GivenAnOwnerRemovedFromTheScope_WhenResolving_ThenAccessIsForbidden()
    {
        // Given — UC-22 took the scope away but left them named as owner (AF-17b)
        var (applications, application, owner, scope) = await SeedAsync(ownerStillOwnsScope: false);

        // When
        var result = await ApplicationManagementAccess.ResolveAsync(
            applications.Query(), scope.PublicId, application.PublicId, (int)Roles.ScopeAdmin, owner.PublicId, ScopeIntents.Change);

        // Then
        Assert.Equal(ApplicationAccess.Forbidden, result.Access);
    }

    [UnitTheory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task GivenNoLiveApplicationInTheScope_WhenResolving_ThenItIsNotFound(
        bool applicationDeleted, bool scopeDeleted, bool otherScope)
    {
        // Given — deleted application, deleted scope, or the route naming another scope
        var (applications, application, _, scope) = await SeedAsync(applicationDeleted, scopeDeleted);
        var routeScope = otherScope ? Guid.NewGuid() : scope.PublicId;

        // When — even a System Admin
        var result = await ApplicationManagementAccess.ResolveAsync(
            applications.Query(), routeScope, application.PublicId, (int)Roles.SystemAdmin, Guid.NewGuid(), ScopeIntents.Change);

        // Then
        Assert.Equal(ApplicationAccess.NotFound, result.Access);
        Assert.Null(result.Application);
    }

    private static async Task<(AsyncFakeRepository<Application, long> Applications, Application Application, Person Owner, Scope Scope)>
        SeedSuspendedAsync(bool ownerIsHolder)
    {
        // The owner SeedAsync makes has Id 1.
        return await SeedAsync(account: new CustomerAccount
        {
            Id = 5,
            PersonId = ownerIsHolder ? 1 : 101,
            Status = CustomerAccountStatuses.Suspended
        });
    }

    [UnitTheory]
    [InlineData(ScopeIntents.Read)]
    [InlineData(ScopeIntents.Delete)]
    public async Task GivenTheHolderOwningTheApplication_WhenReadingOrDeletingInASuspendedScope_ThenAccessIsGranted(
        ScopeIntents intent)
    {
        var (applications, application, owner, scope) = await SeedSuspendedAsync(ownerIsHolder: true);

        var result = await ApplicationManagementAccess.ResolveAsync(
            applications.Query(), scope.PublicId, application.PublicId, (int)Roles.ScopeAdmin, owner.PublicId, intent);

        Assert.Equal(ApplicationAccess.Granted, result.Access);
    }

    [UnitFact]
    public async Task GivenTheHolderOwningTheApplication_WhenChangingInASuspendedScope_ThenAccessIsSuspended()
    {
        var (applications, application, owner, scope) = await SeedSuspendedAsync(ownerIsHolder: true);

        var result = await ApplicationManagementAccess.ResolveAsync(
            applications.Query(), scope.PublicId, application.PublicId, (int)Roles.ScopeAdmin, owner.PublicId,
            ScopeIntents.Change);

        Assert.Equal(ApplicationAccess.Suspended, result.Access);
        Assert.Null(result.Application);
    }

    [UnitTheory]
    [InlineData(ScopeIntents.Read)]
    [InlineData(ScopeIntents.Change)]
    [InlineData(ScopeIntents.Delete)]
    public async Task GivenACoOwningApplicationOwner_WhenAnyIntentInASuspendedScope_ThenAccessIsSuspended(
        ScopeIntents intent)
    {
        var (applications, application, owner, scope) = await SeedSuspendedAsync(ownerIsHolder: false);

        var result = await ApplicationManagementAccess.ResolveAsync(
            applications.Query(), scope.PublicId, application.PublicId, (int)Roles.ScopeAdmin, owner.PublicId, intent);

        Assert.Equal(ApplicationAccess.Suspended, result.Access);
    }

    [UnitFact]
    public async Task GivenASystemAdmin_WhenChangingInASuspendedScope_ThenAccessIsGranted()
    {
        var (applications, application, _, scope) = await SeedSuspendedAsync(ownerIsHolder: false);

        var result = await ApplicationManagementAccess.ResolveAsync(
            applications.Query(), scope.PublicId, application.PublicId, (int)Roles.SystemAdmin, Guid.NewGuid(),
            ScopeIntents.Change);

        Assert.Equal(ApplicationAccess.Granted, result.Access);
    }
}
