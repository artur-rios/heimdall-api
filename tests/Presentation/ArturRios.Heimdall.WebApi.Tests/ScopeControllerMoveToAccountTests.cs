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
using Microsoft.EntityFrameworkCore.Query;
using Npgsql;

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

    /// <summary>
    ///     A scope billed to an account whose holder is logically deleted, as UC-09's suspension leaves it, still
    ///     owned by a co-owner.
    /// </summary>
    private async Task<Frozen> FrozenByDeletionAsync()
    {
        var source = await CustomerSeeds.AccountAsync(db, planId: null, status: CustomerAccountStatuses.NoPlan);
        var scope = await CustomerSeeds.BilledScopeAsync(db, source);
        var coOwner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [scope] });
        await SetHolderAsync(source, x => x.SetProperty(p => p.IsDeleted, true));
        return new Frozen(scope, source, coOwner);
    }

    private async Task SetHolderAsync(
        CustomerAccount account,
        Action<UpdateSettersBuilder<Person>> change)
    {
        await using var context = db.CreateContext();
        await context.Persons.Where(x => x.Id == account.PersonId).ExecuteUpdateAsync(change);
    }

    private async Task<bool> FrozenWhenViewedAsync(Scope scope)
    {
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));
        var response = await Gateway.GetAsync<DataOutput<ScopeOutput?>>($"/api/scopes/{scope.PublicId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response.Body!.Data!.CustomerAccountFrozen;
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
    public async Task GivenASuspendedTarget_WhenMoved_Then402AndTheScopeStays()
    {
        // Given a co-owner's account that is suspended (FR-BI-22)
        var frozen = await FrozenAsync();
        var target = await CustomerSeeds.AccountAsync(
            db, status: CustomerAccountStatuses.Suspended, holder: frozen.CoOwner);

        // When
        var response = await MoveAsync(frozen.Scope, target.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
        Assert.Equal([CustomerAccountMessages.AccountSuspended], response.Body!.Errors);
        Assert.Equal(frozen.Source.Id, (await ReloadAsync(frozen.Scope)).CustomerAccountId);
    }

    // L2: the move takes the target account's row lock, the lock the billing pass and the provider's webhook take, and
    // checks the target as the last of them committed it.
    [FunctionalFact]
    public async Task GivenTheTargetsRowHeldByASuspension_WhenMoved_ThenTheMoveWaitsAndIsRefusedAndTheScopeStays()
    {
        // Given — a co-owner's active account, which the billing pass holds while it suspends it
        var frozen = await FrozenAsync();
        var target = await CustomerSeeds.AccountAsync(db, holder: frozen.CoOwner);
        var (pass, transaction, holderPid) = await LockWaits.HoldAccountLockAsync(db, target.Id);
        Task<HttpOutput<DataOutput<MoveScopeToCustomerAccountCommandOutput?>?>> move;

        await using (pass)
        await using (transaction)
        {
            move = MoveAsync(frozen.Scope, target.PublicId);
            await LockWaits.WaitForLockWaitersAsync(db, holderPid, 1, move);

            // When — the pass suspends the target and commits
            await pass.CustomerAccounts.Where(x => x.Id == target.Id).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.Status, CustomerAccountStatuses.Suspended)
                .SetProperty(x => x.SuspendedAt, DateTime.UtcNow)
                .SetProperty(x => x.DeletionDueAt, DateTime.UtcNow.AddDays(90))
                .SetProperty(x => x.LapseCause, LapseCauses.PaymentFailed));
            await transaction.CommitAsync();
        }

        var response = await move.WaitAsync(TimeSpan.FromSeconds(30));

        // Then — refused as a suspended target is, and the scope stays with its frozen account
        Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
        Assert.Equal([CustomerAccountMessages.AccountSuspended], response.Body!.Errors);
        Assert.Equal(frozen.Source.Id, (await ReloadAsync(frozen.Scope)).CustomerAccountId);
        Assert.True(await ExistsAsync(frozen.Source));
    }

    // The move locks both accounts, the lower id first: held behind the target (the higher id), it already holds the
    // source, and it decides on the target as the session that held it committed it.
    [FunctionalFact]
    public async Task GivenTheHigherIdTargetHeldWhileItIsRestored_WhenMoved_ThenTheMoveHoldsTheSourceWaitsAndMovesTheScope()
    {
        // Given — a co-owner's suspended account, created after the source so its id is the higher, which a session
        // (a payment, say) holds while it restores it
        var frozen = await FrozenAsync();
        var target = await CustomerSeeds.AccountAsync(
            db, status: CustomerAccountStatuses.Suspended, holder: frozen.CoOwner);
        Assert.True(target.Id > frozen.Source.Id);
        var (payment, transaction, holderPid) = await LockWaits.HoldAccountLockAsync(db, target.Id);
        Task<HttpOutput<DataOutput<MoveScopeToCustomerAccountCommandOutput?>?>> move;

        await using (payment)
        await using (transaction)
        {
            move = MoveAsync(frozen.Scope, target.PublicId);
            await LockWaits.WaitForLockWaitersAsync(db, holderPid, 1, move);

            // Then (while it waits) — the move already holds the source's row, the lower id
            Assert.True(await RowLockedAsync(frozen.Source));

            // When — the target is restored and the session commits
            await payment.CustomerAccounts.Where(x => x.Id == target.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, CustomerAccountStatuses.Active));
            await transaction.CommitAsync();
        }

        var response = await move.WaitAsync(TimeSpan.FromSeconds(30));

        // Then — moved, as the restored target allows, and the empty source is gone
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(target.Id, (await ReloadAsync(frozen.Scope)).CustomerAccountId);
        Assert.False(await ExistsAsync(frozen.Source));
    }

    /// <summary>Whether another transaction holds <paramref name="account" />'s row lock: a NOWAIT lock is refused.</summary>
    private async Task<bool> RowLockedAsync(CustomerAccount account)
    {
        await using var context = db.CreateContext();
        await using var transaction = await context.Database.BeginTransactionAsync();
        var table = context.Model.FindEntityType(typeof(CustomerAccount))!.GetSchemaQualifiedTableName();

        var sql = $"SELECT 1 FROM {table} WHERE id = {{0}} FOR UPDATE NOWAIT";

        try
        {
            await context.Database.ExecuteSqlRawAsync(sql, account.Id);
            return false;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            return true;
        }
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

    // The UI offers the move where it applies: it reads the paying account, and whether it is frozen, from the
    // scope itself.
    [FunctionalFact]
    public async Task GivenAFrozenScope_WhenViewed_ThenItsAccountShowsAsFrozen()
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
        Assert.True(single.Body.Data.CustomerAccountFrozen);
        var row = Assert.Single(listed.Body!.Data!, x => x.Id == frozen.Scope.PublicId);
        Assert.Equal(frozen.Source.PublicId, row.CustomerAccountId);
        Assert.True(row.CustomerAccountFrozen);
    }

    [FunctionalFact]
    public async Task GivenABilledScopeWithItsHolder_WhenViewed_ThenItsAccountIsNotFrozen()
    {
        // Given
        var account = await CustomerSeeds.AccountAsync(db);
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.GetAsync<DataOutput<ScopeOutput?>>($"/api/scopes/{scope.PublicId}");

        // Then
        Assert.Equal(account.PublicId, response.Body!.Data!.CustomerAccountId);
        Assert.False(response.Body.Data.CustomerAccountFrozen);
    }

    [FunctionalFact]
    public async Task GivenASuspendedScope_WhenReadByTheHolder_ThenCustomerAccountSuspendedIsTrue()
    {
        // Given
        var account = await CustomerSeeds.AccountAsync(db, status: CustomerAccountStatuses.Suspended);
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        var holder = await CustomerSeeds.HolderAsync(db, account);
        Authorize(TestTokens.For(holder.PublicId, (int)Roles.ScopeAdmin));

        // When
        var single = await Gateway.GetAsync<DataOutput<ScopeOutput?>>($"/api/scopes/{scope.PublicId}");
        var listed = await Gateway.GetAsync<PaginatedOutput<ScopeOutput>>(
            $"/api/scopes?name={Uri.EscapeDataString(scope.Name)}&pageNumber=1&pageSize=50");

        // Then
        Assert.Equal(HttpStatusCode.OK, single.StatusCode);
        Assert.True(single.Body!.Data!.CustomerAccountSuspended);
        Assert.False(single.Body.Data.CustomerAccountFrozen);
        Assert.True(Assert.Single(listed.Body!.Data!, x => x.Id == scope.PublicId).CustomerAccountSuspended);
    }

    [FunctionalFact]
    public async Task GivenAnActiveAccountsScope_WhenViewed_ThenCustomerAccountSuspendedIsFalse()
    {
        // Given
        var account = await CustomerSeeds.AccountAsync(db);
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.GetAsync<DataOutput<ScopeOutput?>>($"/api/scopes/{scope.PublicId}");

        // Then
        Assert.False(response.Body!.Data!.CustomerAccountSuspended);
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
        Assert.False(response.Body.Data.CustomerAccountFrozen);
    }

    // UC-82 moves a frozen scope only: one whose account still has its holder is theirs to pay for.
    [FunctionalFact]
    public async Task GivenAScopeWhoseAccountStillHasItsHolder_WhenMoved_Then409()
    {
        // Given
        var source = await CustomerSeeds.AccountAsync(db);
        var scope = await CustomerSeeds.BilledScopeAsync(db, source);
        var coOwner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [scope] });
        var target = await CustomerSeeds.AccountAsync(db, holder: coOwner);

        // When
        var response = await MoveAsync(scope, target.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal([CustomerAccountMessages.ScopeNotFrozen], response.Body!.Errors);
        Assert.Equal(source.Id, (await ReloadAsync(scope)).CustomerAccountId);
    }

    // A logical deletion freezes the scopes somebody else still owns as surely as a permanent one: they can be
    // moved without waiting for the holder to be erased. The source keeps its holder until then.
    [FunctionalFact]
    public async Task GivenAScopeFrozenByItsHoldersLogicalDeletion_WhenMoved_ThenItIsBilledThere()
    {
        // Given
        var frozen = await FrozenByDeletionAsync();
        var target = await CustomerSeeds.AccountAsync(db, holder: frozen.CoOwner);

        // When
        var response = await MoveAsync(frozen.Scope, target.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(target.Id, (await ReloadAsync(frozen.Scope)).CustomerAccountId);
        Assert.True(await ExistsAsync(frozen.Source));
    }

    [FunctionalFact]
    public async Task GivenAScopeWhoseHolderIsLogicallyDeleted_WhenViewed_ThenItsAccountShowsAsFrozen()
    {
        var frozen = await FrozenByDeletionAsync();

        Assert.True(await FrozenWhenViewedAsync(frozen.Scope));
    }

    // UC-42's suspension freezes them too, but a blocked request suspends nothing.
    [FunctionalFact]
    public async Task GivenAScopeWhoseHolderIsSuspendedForErasure_WhenViewed_ThenItsAccountShowsAsFrozen()
    {
        var account = await CustomerSeeds.AccountAsync(db, planId: null, status: CustomerAccountStatuses.NoPlan);
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        await SetHolderAsync(account, x => x.SetProperty(p => p.ErasureRequestedAt, DateTime.UtcNow));

        Assert.True(await FrozenWhenViewedAsync(scope));
    }

    [FunctionalFact]
    public async Task GivenAScopeWhoseHoldersErasureIsBlocked_WhenViewed_ThenItsAccountIsNotFrozen()
    {
        var account = await CustomerSeeds.AccountAsync(db);
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        await SetHolderAsync(account, x => x
            .SetProperty(p => p.ErasureRequestedAt, DateTime.UtcNow)
            .SetProperty(p => p.ErasureBlockedReason, "blocked"));

        Assert.False(await FrozenWhenViewedAsync(scope));
    }
}
