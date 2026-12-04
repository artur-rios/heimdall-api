using System.Net;
using ArturRios.Configuration.Enums;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Output;
using ArturRios.Util.Http;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for PUT /api/scopes/{scopeId}/customer-account (UC-82): a System Admin moves a frozen scope —
// one billed to an account left without a holder or a plan — to the account of one of its owners, who pays for it
// from then on. The account left behind with no scope goes.
[Collection(nameof(FunctionalCollection))]
public class ScopeControllerMoveToAccountTests(PostgresFixture db) : WebApiTest<Program>(EnvironmentType.Local)
{
    private sealed record Frozen(Scope Scope, CustomerAccount Source, Person CoOwner);

    /// <summary>A scope billed to a holderless account without a plan, still owned by a co-owner.</summary>
    private async Task<Frozen> FrozenAsync(string? name = null)
    {
        var source = await CustomerSeeds.AccountAsync(db, planId: null, status: CustomerAccountStatuses.NoPlan);
        var scope = await CustomerSeeds.BilledScopeAsync(db, source, new ScopeOptions { Name = name });
        var coOwner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [scope] });
        await using var context = db.CreateContext();
        await context.Persons.Where(x => x.Id == source.PersonId).ExecuteDeleteAsync();
        return new Frozen(scope, source, coOwner);
    }

    private Task<HttpOutput<DataOutput<MoveScopeToCustomerAccountCommandOutput?>?>> MoveAsync(
        Scope scope, Guid accountId, int role = (int)Roles.SystemAdmin)
    {
        Authorize(TestTokens.ForRole(role));
        return Gateway.PutAsync<DataOutput<MoveScopeToCustomerAccountCommandOutput?>>(
            $"/api/scopes/{scope.PublicId}/customer-account", new { accountId });
    }

    private async Task<Scope> ReloadAsync(Scope scope)
    {
        await using var context = db.CreateContext();
        return await context.Scopes.AsNoTracking().SingleAsync(x => x.Id == scope.Id);
    }

    private async Task<bool> ExistsAsync(CustomerAccount account)
    {
        await using var context = db.CreateContext();
        return await context.CustomerAccounts.AnyAsync(x => x.Id == account.Id);
    }

    [FunctionalFact]
    public async Task GivenAFrozenScopeAndACoOwnersActiveAccount_WhenMoved_ThenItIsBilledThereAndTheEmptySourceIsDeleted()
    {
        // Given
        var frozen = await FrozenAsync();
        var target = await CustomerSeeds.AccountAsync(db, holder: frozen.CoOwner);

        // When
        var response = await MoveAsync(frozen.Scope, target.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(frozen.Scope.PublicId, response.Body!.Data!.Id);
        Assert.Equal(target.PublicId, response.Body.Data.CustomerAccountId);
        Assert.Equal(target.Id, (await ReloadAsync(frozen.Scope)).CustomerAccountId);
        Assert.False(await ExistsAsync(frozen.Source));
    }

    [FunctionalFact]
    public async Task GivenATargetWhoseHolderIsNotAnOwner_WhenMoved_Then409()
    {
        // Given
        var frozen = await FrozenAsync();
        var target = await CustomerSeeds.AccountAsync(db);

        // When
        var response = await MoveAsync(frozen.Scope, target.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal([CustomerAccountMessages.HolderNotAnOwner], response.Body!.Errors);
        Assert.Equal(frozen.Source.Id, (await ReloadAsync(frozen.Scope)).CustomerAccountId);
    }

    [FunctionalFact]
    public async Task GivenATargetAtItsScopeLimit_WhenMoved_Then403()
    {
        // Given a target whose plan allows one scope, which it already pays for
        var frozen = await FrozenAsync();
        var target = await CustomerSeeds.AccountAsync(
            db, await CustomerSeeds.PlanAsync(db, maxScopes: 1, maxUsers: 10), holder: frozen.CoOwner);
        await CustomerSeeds.BilledScopeAsync(db, target);

        // When
        var response = await MoveAsync(frozen.Scope, target.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal([CustomerAccountMessages.ScopeLimitReached], response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenANameTakenWithinTheTarget_WhenMoved_Then409()
    {
        // Given
        var name = $"Taken {Guid.NewGuid():N}";
        var frozen = await FrozenAsync(name);
        var target = await CustomerSeeds.AccountAsync(
            db, await CustomerSeeds.PlanAsync(db, maxScopes: 5, maxUsers: 10), holder: frozen.CoOwner);
        await CustomerSeeds.BilledScopeAsync(db, target, new ScopeOptions { Name = name.ToUpperInvariant() });

        // When
        var response = await MoveAsync(frozen.Scope, target.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal([ScopeMessages.NameAlreadyExists], response.Body!.Errors);
    }

    // A logically deleted scope's name still counts within its account, as the unique index has it.
    [FunctionalFact]
    public async Task GivenANameTakenByASoftDeletedScopeInTheTarget_WhenMoved_Then409()
    {
        // Given
        var name = $"Gone {Guid.NewGuid():N}";
        var frozen = await FrozenAsync(name);
        var target = await CustomerSeeds.AccountAsync(
            db, await CustomerSeeds.PlanAsync(db, maxScopes: 5, maxUsers: 10), holder: frozen.CoOwner);
        await CustomerSeeds.BilledScopeAsync(db, target, new ScopeOptions { Name = name.ToLowerInvariant(), IsDeleted = true });

        // When
        var response = await MoveAsync(frozen.Scope, target.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal([ScopeMessages.NameAlreadyExists], response.Body!.Errors);
        Assert.Equal(frozen.Source.Id, (await ReloadAsync(frozen.Scope)).CustomerAccountId);
    }

    [FunctionalFact]
    public async Task GivenAnUnknownAccount_WhenMoved_Then404()
    {
        var frozen = await FrozenAsync();

        var response = await MoveAsync(frozen.Scope, Guid.NewGuid());

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal([CustomerAccountMessages.AccountNotFound], response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenAnUnbilledScope_WhenMoved_Then409()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db);
        var owner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [scope] });
        var target = await CustomerSeeds.AccountAsync(db, holder: owner);

        // When
        var response = await MoveAsync(scope, target.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal([CustomerAccountMessages.ScopeNotBilled], response.Body!.Errors);
        Assert.Null((await ReloadAsync(scope)).CustomerAccountId);
    }

    [FunctionalFact]
    public async Task GivenADeletedScope_WhenMoved_Then404()
    {
        var frozen = await FrozenAsync();
        var target = await CustomerSeeds.AccountAsync(db, holder: frozen.CoOwner);
        await using (var context = db.CreateContext())
        {
            await context.Scopes.Where(x => x.Id == frozen.Scope.Id)
                .ExecuteUpdateAsync(x => x.SetProperty(s => s.IsDeleted, true));
        }

        var response = await MoveAsync(frozen.Scope, target.PublicId);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal([ScopeMessages.ScopeNotFound], response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenAScopeAdmin_WhenMoving_Then403()
    {
        var frozen = await FrozenAsync();
        var target = await CustomerSeeds.AccountAsync(db, holder: frozen.CoOwner);

        var response = await MoveAsync(frozen.Scope, target.PublicId, (int)Roles.ScopeAdmin);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(frozen.Source.Id, (await ReloadAsync(frozen.Scope)).CustomerAccountId);
    }

    // The UI offers the move where it applies: it reads the paying account, and whether it lost its holder, from
    // the scope itself.
    [FunctionalFact]
    public async Task GivenAFrozenScope_WhenViewed_ThenItsAccountShowsAsHolderless()
    {
        // Given
        var frozen = await FrozenAsync();
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var single = await Gateway.GetAsync<DataOutput<ScopeOutput?>>($"/api/scopes/{frozen.Scope.PublicId}");
        var listed = await Gateway.GetAsync<PaginatedOutput<ScopeOutput>>(
            $"/api/scopes?name={Uri.EscapeDataString(frozen.Scope.Name)}&pageNumber=1&pageSize=50");

        // Then
        Assert.Equal(HttpStatusCode.OK, single.StatusCode);
        Assert.Equal(frozen.Source.PublicId, single.Body!.Data!.CustomerAccountId);
        Assert.True(single.Body.Data.CustomerAccountHolderless);
        var row = Assert.Single(listed.Body!.Data!, x => x.Id == frozen.Scope.PublicId);
        Assert.Equal(frozen.Source.PublicId, row.CustomerAccountId);
        Assert.True(row.CustomerAccountHolderless);
    }

    [FunctionalFact]
    public async Task GivenABilledScopeWithItsHolder_WhenViewed_ThenItsAccountIsNotHolderless()
    {
        // Given
        var account = await CustomerSeeds.AccountAsync(db);
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.GetAsync<DataOutput<ScopeOutput?>>($"/api/scopes/{scope.PublicId}");

        // Then
        Assert.Equal(account.PublicId, response.Body!.Data!.CustomerAccountId);
        Assert.False(response.Body.Data.CustomerAccountHolderless);
    }

    [FunctionalFact]
    public async Task GivenAnUnbilledScope_WhenViewed_ThenItHasNoAccount()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.GetAsync<DataOutput<ScopeOutput?>>($"/api/scopes/{scope.PublicId}");

        // Then
        Assert.Null(response.Body!.Data!.CustomerAccountId);
        Assert.False(response.Body.Data.CustomerAccountHolderless);
    }
}
