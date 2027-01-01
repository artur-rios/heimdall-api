using System.Net;
using ArturRios.Configuration.Enums;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Data.Persistence;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Output;
using ArturRios.Util.Http;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for the cascade of a customer's deletion to the billed scopes they alone own (UC-09, UC-10,
// UC-42 and the anonymisation pass), the payer guard on UC-22, and UC-05's cleanup of a holderless account. A
// billed scope somebody else owns stays, frozen: its account loses its plan and takes no new users. An unbilled
// scope the person alone owns still refuses the deletion (NFR-12).
[Collection(nameof(FunctionalCollection))]
public class CustomerScopeCascadeTests(PostgresFixture db) : WebApiTest<Program>(EnvironmentType.Local)
{
    private sealed record Customer(CustomerAccount Account, Person Holder, Scope Sole, Person SoleMember);

    /// <summary>A complimentary customer with one billed scope they alone own, with one User in it.</summary>
    private async Task<Customer> CustomerAsync()
    {
        var account = await CustomerSeeds.AccountAsync(db);
        await using (var context = db.CreateContext())
        {
            context.Attach(account);
            account.IsComplimentary = true;
            account.ComplimentaryUntil = DateTime.UtcNow.AddDays(30);
            await context.SaveChangesAsync();
        }

        var sole = await CustomerSeeds.BilledScopeAsync(db, account);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = sole });
        return new Customer(account, await CustomerSeeds.HolderAsync(db, account), sole, member);
    }

    private async Task<Scope> CoOwnedScopeAsync(CustomerAccount account)
    {
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Name = "Grace", Owns = [scope] });
        return scope;
    }

    private async Task<Scope?> ScopeAsync(Scope scope)
    {
        await using var context = db.CreateContext();
        return await context.Scopes.AsNoTracking().SingleOrDefaultAsync(x => x.Id == scope.Id);
    }

    private async Task<Person?> PersonAsync(Person person)
    {
        await using var context = db.CreateContext();
        return await context.Persons.AsNoTracking().SingleOrDefaultAsync(x => x.Id == person.Id);
    }

    private async Task<CustomerAccount?> AccountAsync(CustomerAccount account)
    {
        await using var context = db.CreateContext();
        return await context.CustomerAccounts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == account.Id);
    }

    private Task<HttpStatusCode> DeleteAsync(Person person) => SendAsSystemAdminAsync($"/api/persons/{person.PublicId}");

    private Task<HttpStatusCode> HardDeleteAsync(Person person) =>
        SendAsSystemAdminAsync($"/api/persons/{person.PublicId}/hard");

    private async Task<HttpStatusCode> SendAsSystemAdminAsync(string route)
    {
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));
        var response = await Gateway.DeleteAsync<DataOutput<object?>>(route);
        return response.StatusCode;
    }

    [FunctionalFact]
    public async Task GivenACustomer_WhenLogicallyDeleted_ThenTheirSoleScopeIsSoftDeletedAndTheAccountIsNoPlan()
    {
        // Given
        var customer = await CustomerAsync();

        // When
        var status = await DeleteAsync(customer.Holder);

        // Then
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True((await ScopeAsync(customer.Sole))!.IsDeleted);
        Assert.True((await PersonAsync(customer.SoleMember))!.IsDeleted);
        var account = (await AccountAsync(customer.Account))!;
        Assert.Equal(CustomerAccountStatuses.NoPlan, account.Status);
        Assert.False(account.IsComplimentary);
        Assert.Null(account.ComplimentaryUntil);
        Assert.Equal(customer.Holder.Id, account.PersonId);
    }

    // L1: the holder's deletion takes the account's row lock, as the provider's webhook, a grant and the billing pass
    // do, and writes the account as the last of them committed it. Here the webhook (an AF-79h ended event) forgets the
    // account's pending checkout and moves its newest event's time while the deletion waits. (A subscription id can't
    // stand in: with billing off, as here, any subscription refuses the deletion, AF-09h.)
    [FunctionalTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenTheAccountsRowHeld_WhenTheHolderIsDeleted_ThenTheDeletionWaitsAndKeepsWhatTheHolderCommitted(
        bool hard)
    {
        // Given — a customer with a pending checkout, and, for UC-10, a co-owned scope that keeps the account
        var customer = await CustomerAsync();

        if (hard)
        {
            await CoOwnedScopeAsync(customer.Account);
        }

        var lastEventAt = DateTime.UtcNow.AddDays(-2);
        await using (var context = db.CreateContext())
        {
            await context.CustomerAccounts.Where(x => x.Id == customer.Account.Id).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.PendingCheckoutId, "txn_open")
                .SetProperty(x => x.PendingCheckoutProvider, "fake")
                .SetProperty(x => x.LastBillingEventAt, lastEventAt));
        }

        var newestEventAt = DateTime.UtcNow.AddMinutes(-1);
        var (webhook, transaction, holderPid) = await LockWaits.HoldAccountLockAsync(db, customer.Account.Id);
        Task<HttpStatusCode> deletion;

        await using (webhook)
        await using (transaction)
        {
            deletion = hard ? HardDeleteAsync(customer.Holder) : DeleteAsync(customer.Holder);
            await LockWaits.WaitForLockWaitersAsync(db, holderPid, 1, deletion);

            // When — the webhook forgets the checkout and commits
            await webhook.CustomerAccounts.Where(x => x.Id == customer.Account.Id).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.PendingCheckoutId, (string?)null)
                .SetProperty(x => x.PendingCheckoutProvider, (string?)null)
                .SetProperty(x => x.LastBillingEventAt, newestEventAt));
            await transaction.CommitAsync();
        }

        var status = await deletion.WaitAsync(TimeSpan.FromSeconds(30));

        // Then — the account loses its plan, and keeps what the webhook wrote
        Assert.Equal(HttpStatusCode.OK, status);
        var account = (await AccountAsync(customer.Account))!;
        Assert.Equal(CustomerAccountStatuses.NoPlan, account.Status);
        Assert.False(account.IsComplimentary);
        Assert.Equal(hard ? null : customer.Holder.Id, account.PersonId);
        Assert.Null(account.PendingCheckoutId);
        Assert.Null(account.PendingCheckoutProvider);
        Assert.Equal(newestEventAt, account.LastBillingEventAt!.Value, TimeSpan.FromMilliseconds(1));
    }

    /// <summary>Puts <paramref name="account" /> in a suspension, with its grace, deletion date and cause.</summary>
    private async Task SuspendAsync(CustomerAccount account)
    {
        await using var context = db.CreateContext();
        context.Attach(account);
        account.Status = CustomerAccountStatuses.Suspended;
        account.IsComplimentary = false;
        account.ComplimentaryUntil = null;
        account.GraceEndsAt = DateTime.UtcNow.AddDays(-1);
        account.SuspendedAt = DateTime.UtcNow.AddDays(-1);
        account.DeletionDueAt = DateTime.UtcNow.AddDays(89);
        account.LapseCause = LapseCauses.PaymentFailed;
        await context.SaveChangesAsync();
    }

    private static void AssertNoLapse(CustomerAccount account)
    {
        Assert.Equal(CustomerAccountStatuses.NoPlan, account.Status);
        Assert.Null(account.GraceEndsAt);
        Assert.Null(account.SuspendedAt);
        Assert.Null(account.DeletionDueAt);
        Assert.Null(account.LapseCause);
    }

    [FunctionalFact]
    public async Task GivenASuspendedCustomer_WhenLogicallyDeleted_ThenTheAccountIsNoPlanWithNoLapse()
    {
        // Given — a holder whose account is suspended, with a deletion date
        var customer = await CustomerAsync();
        await SuspendAsync(customer.Account);

        // When
        var status = await DeleteAsync(customer.Holder);

        // Then — NoPlan shows no deletion date (UC-81)
        Assert.Equal(HttpStatusCode.OK, status);
        AssertNoLapse((await AccountAsync(customer.Account))!);
    }

    [FunctionalFact]
    public async Task GivenASuspendedCustomer_WhenHardDeleted_ThenTheHolderlessAccountHasNoLapse()
    {
        // Given — a co-owned scope keeps the account, holderless
        var customer = await CustomerAsync();
        await CoOwnedScopeAsync(customer.Account);
        await SuspendAsync(customer.Account);

        // When
        var status = await HardDeleteAsync(customer.Holder);

        // Then
        Assert.Equal(HttpStatusCode.OK, status);
        var account = (await AccountAsync(customer.Account))!;
        Assert.Null(account.PersonId);
        AssertNoLapse(account);
    }

    [FunctionalFact]
    public async Task GivenACustomer_WhenLogicallyDeleted_ThenTheCoOwnedScopeStaysAndRefusesNewUsers()
    {
        // Given
        var customer = await CustomerAsync();
        var shared = await CoOwnedScopeAsync(customer.Account);

        // When
        var status = await DeleteAsync(customer.Holder);

        // Then
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False((await ScopeAsync(shared))!.IsDeleted);
        await using var context = db.CreateContext();
        Assert.Equal(LimitRefusal.NotActive, await TestCustomerLimits.For(context).CheckNewUserAsync(shared.Id));
    }

    [FunctionalFact]
    public async Task GivenACustomer_WhenHardDeleted_ThenTheSoleScopesAreGoneAndTheAccountIsHolderless()
    {
        // Given
        var customer = await CustomerAsync();
        var shared = await CoOwnedScopeAsync(customer.Account);

        // When
        var status = await HardDeleteAsync(customer.Holder);

        // Then
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Null(await ScopeAsync(customer.Sole));
        Assert.Null(await PersonAsync(customer.SoleMember));
        Assert.Null(await PersonAsync(customer.Holder));
        Assert.NotNull(await ScopeAsync(shared));
        var account = (await AccountAsync(customer.Account))!;
        Assert.Null(account.PersonId);
        Assert.Equal(CustomerAccountStatuses.NoPlan, account.Status);
    }

    [FunctionalFact]
    public async Task GivenACustomerWithOnlySoleScopes_WhenHardDeleted_ThenTheAccountIsDeletedToo()
    {
        // Given
        var customer = await CustomerAsync();

        // When
        var status = await HardDeleteAsync(customer.Holder);

        // Then
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Null(await ScopeAsync(customer.Sole));
        Assert.Null(await AccountAsync(customer.Account));
    }

    [FunctionalFact]
    public async Task GivenACustomerAlreadyLogicallyDeleted_WhenHardDeleted_ThenTheSoftDeletedSoleScopeIsGone()
    {
        // Given
        var customer = await CustomerAsync();
        Assert.Equal(HttpStatusCode.OK, await DeleteAsync(customer.Holder));

        // When
        var status = await HardDeleteAsync(customer.Holder);

        // Then
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Null(await ScopeAsync(customer.Sole));
        Assert.Null(await AccountAsync(customer.Account));
    }

    [FunctionalFact]
    public async Task GivenACustomer_WhenErasureIsRequested_ThenItIsNotBlockedAndTheSoleScopeIsSoftDeleted()
    {
        // Given
        var customer = await CustomerAsync();
        Authorize(TestTokens.For(customer.Holder.PublicId, (int)Roles.ScopeAdmin));

        // When
        var response = await Gateway.PostAsync<DataOutput<RequestErasureCommandOutput?>>(
            "/api/auth/erasure-request", new { password = Seeds.Password });

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Body!.Data!.Blocked);
        Assert.True((await PersonAsync(customer.Holder))!.IsDeleted);
        Assert.True((await ScopeAsync(customer.Sole))!.IsDeleted);
        Assert.Equal(CustomerAccountStatuses.NoPlan, (await AccountAsync(customer.Account))!.Status);
    }

    [FunctionalFact]
    public async Task GivenAnErasureDue_WhenTheAnonymisationPassRuns_ThenTheSoleScopesAreHardDeleted()
    {
        // Given a customer suspended long ago, past the window, their sole scope soft-deleted with them
        var customer = await CustomerAsync();
        Assert.Equal(HttpStatusCode.OK, await DeleteAsync(customer.Holder));
        await using (var context = db.CreateContext())
        {
            await context.Persons.Where(x => x.Id == customer.Holder.Id)
                .ExecuteUpdateAsync(x => x.SetProperty(p => p.DeletedAt, DateTime.UtcNow.AddDays(-400)));
        }

        // When
        await using (var context = db.CreateContext())
        {
            await IdentityAnonymisationTests.Handler(context).HandleAsync(new AnonymiseExpiredDeletionsCommand());
        }

        // Then
        Assert.NotNull((await PersonAsync(customer.Holder))!.AnonymisedAt);
        Assert.Null(await ScopeAsync(customer.Sole));
        Assert.Null(await AccountAsync(customer.Account));
    }

    [FunctionalFact]
    public async Task GivenAnErasureDueWithACoOwnedScope_WhenTheAnonymisationPassRuns_ThenTheAccountIsHolderless()
    {
        // Given
        var customer = await CustomerAsync();
        var shared = await CoOwnedScopeAsync(customer.Account);
        Assert.Equal(HttpStatusCode.OK, await DeleteAsync(customer.Holder));
        await using (var context = db.CreateContext())
        {
            await context.Persons.Where(x => x.Id == customer.Holder.Id)
                .ExecuteUpdateAsync(x => x.SetProperty(p => p.DeletedAt, DateTime.UtcNow.AddDays(-400)));
        }

        // When
        await using (var context = db.CreateContext())
        {
            await IdentityAnonymisationTests.Handler(context).HandleAsync(new AnonymiseExpiredDeletionsCommand());
        }

        // Then
        Assert.NotNull(await ScopeAsync(shared));
        Assert.Null((await AccountAsync(customer.Account))!.PersonId);
    }

    [FunctionalFact]
    public async Task GivenAScopeAdminWhoIsLastOwnerOfAnUnbilledScope_WhenDeleted_Then409AsBefore()
    {
        // Given a customer who also alone owns an unbilled scope
        var customer = await CustomerAsync();
        var unbilled = await Seeds.ScopeAsync(db);
        await using (var context = db.CreateContext())
        {
            context.ScopeOwners.Add(new ScopeOwner { ScopeId = unbilled.Id, PersonId = customer.Holder.Id });
            await context.SaveChangesAsync();
        }

        // When
        var status = await DeleteAsync(customer.Holder);

        // Then — refused, and nothing of theirs touched
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.False((await PersonAsync(customer.Holder))!.IsDeleted);
        Assert.False((await ScopeAsync(customer.Sole))!.IsDeleted);
        Assert.Equal(CustomerAccountStatuses.Active, (await AccountAsync(customer.Account))!.Status);
    }

    [FunctionalFact]
    public async Task GivenTheImpact_WhenTheDeletionRuns_ThenExactlyTheListedScopesAreDeleted()
    {
        // Given two sole scopes and a co-owned one, previewed
        var customer = await CustomerAsync();
        var secondSole = await CustomerSeeds.BilledScopeAsync(db, customer.Account);
        var shared = await CoOwnedScopeAsync(customer.Account);
        Authorize(TestTokens.For(customer.Holder.PublicId, (int)Roles.ScopeAdmin));
        var impact = (await Gateway.GetAsync<DataOutput<DeletionImpactOutput?>>("/api/persons/me/deletion-impact"))
            .Body!.Data!;

        // When
        Assert.Equal(HttpStatusCode.OK, await DeleteAsync(customer.Holder));

        // Then
        await using var context = db.CreateContext();
        var deleted = await context.Scopes
            .Where(x => x.IsDeleted && x.Owners.Any(o => o.PersonId == customer.Holder.Id))
            .Select(x => x.PublicId)
            .ToListAsync();
        Assert.Equal(new[] { customer.Sole.PublicId, secondSole.PublicId }.Order(), impact.Deleted.Select(x => x.Id).Order());
        Assert.Equal(impact.Deleted.Select(x => x.Id).Order(), deleted.Order());
        Assert.Equal([shared.PublicId], impact.Frozen.Select(x => x.Id));
    }

    [FunctionalFact]
    public async Task GivenACoOwnerAddedAfterThePreview_WhenTheDeletionRuns_ThenThatScopeIsKept()
    {
        // Given
        var customer = await CustomerAsync();
        Authorize(TestTokens.For(customer.Holder.PublicId, (int)Roles.ScopeAdmin));
        var impact = (await Gateway.GetAsync<DataOutput<DeletionImpactOutput?>>("/api/persons/me/deletion-impact"))
            .Body!.Data!;
        Assert.Equal(customer.Sole.PublicId, Assert.Single(impact.Deleted).Id);
        await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [customer.Sole] });

        // When
        Assert.Equal(HttpStatusCode.OK, await DeleteAsync(customer.Holder));

        // Then
        Assert.False((await ScopeAsync(customer.Sole))!.IsDeleted);
    }

    [FunctionalFact]
    public async Task GivenTheLiveHolder_WhenRemovedFromTheirBilledScope_Then409()
    {
        // Given
        var customer = await CustomerAsync();
        var shared = await CoOwnedScopeAsync(customer.Account);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.DeleteAsync<DataOutput<RemoveScopeOwnerCommandOutput?>>(
            $"/api/scopes/{shared.PublicId}/owners/{customer.Holder.PublicId}");

        // Then
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal([CustomerAccountMessages.PayerCannotBeRemoved], response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenACoOwner_WhenRemovedFromABilledScope_Then200()
    {
        // Given
        var customer = await CustomerAsync();
        var coOwner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [customer.Sole] });
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.DeleteAsync<DataOutput<RemoveScopeOwnerCommandOutput?>>(
            $"/api/scopes/{customer.Sole.PublicId}/owners/{coOwner.PublicId}");

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenAHolderlessAccountsLastScope_WhenHardDeleted_ThenTheAccountIsDeletedToo()
    {
        // Given an account whose holder is gone, with one frozen scope left
        var customer = await CustomerAsync();
        var shared = await CoOwnedScopeAsync(customer.Account);
        Assert.Equal(HttpStatusCode.OK, await HardDeleteAsync(customer.Holder));

        // When
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));
        var response = await Gateway.DeleteAsync<DataOutput<HardDeleteScopeCommandOutput?>>(
            $"/api/scopes/{shared.PublicId}/hard");

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(await AccountAsync(customer.Account));
    }

    // A restricted owner is still an owner (the restriction is theirs to lift): the scope they pay for stays when
    // the co-owner is deleted.
    [FunctionalFact]
    public async Task GivenARestrictedHolder_WhenTheirCoOwnerIsDeleted_ThenTheScopeStays()
    {
        // Given
        var customer = await CustomerAsync();
        var coOwner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [customer.Sole] });
        await using (var context = db.CreateContext())
        {
            await context.Persons.Where(x => x.Id == customer.Holder.Id)
                .ExecuteUpdateAsync(x => x.SetProperty(p => p.ProcessingRestrictedAt, DateTime.UtcNow));
        }

        // When
        var status = await DeleteAsync(coOwner);

        // Then
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False((await ScopeAsync(customer.Sole))!.IsDeleted);
        Assert.False((await PersonAsync(customer.SoleMember))!.IsDeleted);
    }

    private async Task SubscribeAsync(CustomerAccount account)
    {
        await using var context = db.CreateContext();
        await context.CustomerAccounts.Where(x => x.Id == account.Id)
            .ExecuteUpdateAsync(x => x.SetProperty(a => a.BillingSubscriptionId, $"sub_{Guid.NewGuid():N}"));
    }

    [FunctionalFact]
    public async Task GivenALiveSubscription_WhenASystemAdminDeletesTheHolder_Then409AndNothingIsDeleted()
    {
        // Given
        var customer = await CustomerAsync();
        await SubscribeAsync(customer.Account);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.DeleteAsync<DataOutput<object?>>($"/api/persons/{customer.Holder.PublicId}");

        // Then
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains(CustomerAccountMessages.SubscriptionBlocksDeletion, response.Body!.Errors);
        Assert.False((await PersonAsync(customer.Holder))!.IsDeleted);
        Assert.False((await ScopeAsync(customer.Sole))!.IsDeleted);
        Assert.Equal(CustomerAccountStatuses.Active, (await AccountAsync(customer.Account))!.Status);
    }

    [FunctionalFact]
    public async Task GivenALiveSubscription_WhenHardDeleted_Then409()
    {
        // Given
        var customer = await CustomerAsync();
        await SubscribeAsync(customer.Account);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.DeleteAsync<DataOutput<object?>>($"/api/persons/{customer.Holder.PublicId}/hard");

        // Then
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains(CustomerAccountMessages.SubscriptionBlocksDeletion, response.Body!.Errors);
        Assert.NotNull(await PersonAsync(customer.Holder));
        Assert.NotNull(await ScopeAsync(customer.Sole));
        Assert.NotNull(await AccountAsync(customer.Account));
    }

    [FunctionalFact]
    public async Task GivenALiveSubscription_WhenTheAnonymisationPassRuns_ThenThePersonIsSkipped()
    {
        // Given a customer suspended long ago, past the window, whose subscription is live
        var customer = await CustomerAsync();
        Assert.Equal(HttpStatusCode.OK, await DeleteAsync(customer.Holder));
        await SubscribeAsync(customer.Account);
        await using (var context = db.CreateContext())
        {
            await context.Persons.Where(x => x.Id == customer.Holder.Id)
                .ExecuteUpdateAsync(x => x.SetProperty(p => p.DeletedAt, DateTime.UtcNow.AddDays(-400)));
        }

        // When
        await using (var context = db.CreateContext())
        {
            await IdentityAnonymisationTests.Handler(context).HandleAsync(new AnonymiseExpiredDeletionsCommand());
        }

        // Then
        Assert.Null((await PersonAsync(customer.Holder))!.AnonymisedAt);
        Assert.NotNull(await ScopeAsync(customer.Sole));
        Assert.NotNull(await AccountAsync(customer.Account));

        // And once the subscription is gone, the next run takes the person
        await using (var context = db.CreateContext())
        {
            await context.CustomerAccounts.Where(x => x.Id == customer.Account.Id)
                .ExecuteUpdateAsync(x => x.SetProperty(a => a.BillingSubscriptionId, (string?)null));
        }

        await using (var context = db.CreateContext())
        {
            await IdentityAnonymisationTests.Handler(context).HandleAsync(new AnonymiseExpiredDeletionsCommand());
        }

        Assert.NotNull((await PersonAsync(customer.Holder))!.AnonymisedAt);
    }

    // Ruling AF: the subscription guard (FR-BI-18) is asked under the account's row lock, so a checkout that completes
    // while the deletion waits for the lock refuses it, rather than leaving a live subscription on an account without
    // a plan or a holder.
    [FunctionalTheory]
    [InlineData("delete")]
    [InlineData("hard")]
    [InlineData("erasure")]
    public async Task GivenACheckoutCompletingWhileTheAccountIsHeld_WhenTheHolderIsDeleted_ThenItWaitsAnd409sAndNothingIsDeleted(
        string kind)
    {
        // Given
        var customer = await CustomerAsync();
        var (webhook, transaction, holderPid) = await LockWaits.HoldAccountLockAsync(db, customer.Account.Id);
        var subscription = $"sub_{Guid.NewGuid():N}";
        Task<HttpOutput<DataOutput<object?>?>> deletion;

        await using (webhook)
        await using (transaction)
        {
            deletion = kind switch
            {
                "erasure" => EraseAsync(customer.Holder),
                "hard" => AsSystemAdmin(() =>
                    Gateway.DeleteAsync<DataOutput<object?>>($"/api/persons/{customer.Holder.PublicId}/hard")),
                _ => AsSystemAdmin(() =>
                    Gateway.DeleteAsync<DataOutput<object?>>($"/api/persons/{customer.Holder.PublicId}"))
            };
            await LockWaits.WaitForLockWaitersAsync(db, holderPid, 1, deletion);

            // When — the provider's webhook records the subscription the checkout started, and commits
            await SubscribeWithAsync(webhook, customer.Account, subscription);
            await transaction.CommitAsync();
        }

        var response = await deletion.WaitAsync(TimeSpan.FromSeconds(30));

        // Then
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal([CustomerAccountMessages.SubscriptionBlocksDeletion], response.Body!.Errors);
        var holder = (await PersonAsync(customer.Holder))!;
        Assert.False(holder.IsDeleted);
        Assert.Null(holder.ErasureRequestedAt);
        Assert.False((await ScopeAsync(customer.Sole))!.IsDeleted);
        Assert.False((await PersonAsync(customer.SoleMember))!.IsDeleted);
        var account = (await AccountAsync(customer.Account))!;
        Assert.Equal(CustomerAccountStatuses.Active, account.Status);
        Assert.Equal(subscription, account.BillingSubscriptionId);
        Assert.Equal(customer.Holder.Id, account.PersonId);
    }

    [FunctionalFact]
    public async Task GivenACheckoutCompletingWhileTheAccountIsHeld_WhenTheBlockedErasureIsRetried_ThenTheSuspensionStillWaits()
    {
        // Given — an erasure the customer requested while it was blocked (AF-42d), no longer blocked: the pass's retry
        // would suspend them now
        var customer = await CustomerAsync();
        await using (var context = db.CreateContext())
        {
            await context.Persons.Where(x => x.Id == customer.Holder.Id).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.ErasureRequestedAt, DateTime.UtcNow.AddDays(-1))
                .SetProperty(x => x.ErasureBlockedReason, ErasureMessages.BlockedByLastScopeOwnership));
        }

        var subscription = $"sub_{Guid.NewGuid():N}";
        var (webhook, transaction, holderPid) = await LockWaits.HoldAccountLockAsync(db, customer.Account.Id);
        Task pass;

        await using (webhook)
        await using (transaction)
        {
            pass = Task.Run(async () =>
            {
                await using var context = db.CreateContext();
                await IdentityAnonymisationTests.Handler(context).HandleAsync(new AnonymiseExpiredDeletionsCommand());
            });
            await LockWaits.WaitForLockWaitersAsync(db, holderPid, 1, pass);

            // When — a subscription lands on the account while the retry waits for it
            await SubscribeWithAsync(webhook, customer.Account, subscription);
            await transaction.CommitAsync();
        }

        try
        {
            await pass.WaitAsync(TimeSpan.FromSeconds(30));

            // Then — the suspension still waits (FR-BI-18), and nothing of the customer's went
            var holder = (await PersonAsync(customer.Holder))!;
            Assert.False(holder.IsDeleted);
            Assert.NotNull(holder.ErasureBlockedReason);
            Assert.False((await ScopeAsync(customer.Sole))!.IsDeleted);
            var account = (await AccountAsync(customer.Account))!;
            Assert.Equal(CustomerAccountStatuses.Active, account.Status);
            Assert.Equal(subscription, account.BillingSubscriptionId);
        }
        finally
        {
            // The database is shared with the other functional classes, and every later pass would take this blocked
            // request up again: the request and the subscription go.
            await using var context = db.CreateContext();
            await context.Persons.Where(x => x.Id == customer.Holder.Id).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.ErasureRequestedAt, (DateTime?)null)
                .SetProperty(x => x.ErasureBlockedReason, (string?)null));
            await UnsubscribeAsync(customer.Account);
        }
    }

    [FunctionalFact]
    public async Task GivenACheckoutCompletingWhileTheAccountIsHeld_WhenTheAnonymisationPassRuns_ThenThePersonIsSkipped()
    {
        // Given a customer suspended long ago, past the window
        var customer = await CustomerAsync();
        Assert.Equal(HttpStatusCode.OK, await DeleteAsync(customer.Holder));
        await using (var context = db.CreateContext())
        {
            await context.Persons.Where(x => x.Id == customer.Holder.Id)
                .ExecuteUpdateAsync(x => x.SetProperty(p => p.DeletedAt, DateTime.UtcNow.AddDays(-400)));
        }

        var (webhook, transaction, holderPid) = await LockWaits.HoldAccountLockAsync(db, customer.Account.Id);
        var subscription = $"sub_{Guid.NewGuid():N}";
        Task pass;

        await using (webhook)
        await using (transaction)
        {
            pass = Task.Run(async () =>
            {
                await using var context = db.CreateContext();
                await IdentityAnonymisationTests.Handler(context).HandleAsync(new AnonymiseExpiredDeletionsCommand());
            });
            await LockWaits.WaitForLockWaitersAsync(db, holderPid, 1, pass);

            // When — a subscription lands on the account while the pass waits for it
            await SubscribeWithAsync(webhook, customer.Account, subscription);
            await transaction.CommitAsync();
        }

        try
        {
            await pass.WaitAsync(TimeSpan.FromSeconds(30));

            // Then
            Assert.Null((await PersonAsync(customer.Holder))!.AnonymisedAt);
            Assert.NotNull(await ScopeAsync(customer.Sole));
            Assert.Equal(subscription, (await AccountAsync(customer.Account))!.BillingSubscriptionId);
        }
        finally
        {
            // The database is shared with the other functional classes. A person held by a subscription is left out of
            // the pass's selection (only one whose subscription lands mid-run, as here, is skipped), but stays past
            // their window and counted as held in every later run: the subscription goes, and the next pass takes them.
            await UnsubscribeAsync(customer.Account);
        }

        // And once the subscription is gone, the next run takes the person
        await using (var context = db.CreateContext())
        {
            await IdentityAnonymisationTests.Handler(context).HandleAsync(new AnonymiseExpiredDeletionsCommand());
        }

        Assert.NotNull((await PersonAsync(customer.Holder))!.AnonymisedAt);
    }

    private async Task UnsubscribeAsync(CustomerAccount account)
    {
        await using var context = db.CreateContext();
        await context.CustomerAccounts.Where(x => x.Id == account.Id).ExecuteUpdateAsync(set => set
            .SetProperty(x => x.BillingSubscriptionId, (string?)null)
            .SetProperty(x => x.BillingProvider, (string?)null));
    }

    private static Task SubscribeWithAsync(AppDbContext context, CustomerAccount account, string subscription) =>
        context.CustomerAccounts.Where(x => x.Id == account.Id).ExecuteUpdateAsync(set => set
            .SetProperty(x => x.BillingSubscriptionId, subscription)
            .SetProperty(x => x.BillingProvider, "fake")
            .SetProperty(x => x.PendingCheckoutId, (string?)null)
            .SetProperty(x => x.PendingCheckoutProvider, (string?)null));

    private Task<HttpOutput<DataOutput<object?>?>> AsSystemAdmin(Func<Task<HttpOutput<DataOutput<object?>?>>> send)
    {
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));
        return send();
    }

    private Task<HttpOutput<DataOutput<object?>?>> EraseAsync(Person holder)
    {
        Authorize(TestTokens.For(holder.PublicId, (int)Roles.ScopeAdmin));
        return Gateway.PostAsync<DataOutput<object?>>("/api/auth/erasure-request", new { password = Seeds.Password });
    }

    [FunctionalFact]
    public async Task GivenAScopeBilledBetweenTheReadAndTheLock_WhenTheBilledScopesArePurged_ThenItThrowsAndNothingIsDeleted()
    {
        // Given — a billed scope, and another billed to the same account by someone else right after the purge read
        // the list, before its locks were taken
        var account = await CustomerSeeds.AccountAsync(db);
        var billed = await CustomerSeeds.BilledScopeAsync(db, account);
        var late = await Seeds.ScopeAsync(db);

        await using var context = db.CreateContext();
        var locks = new BillingWhileLocking(new InvariantLocks(context), async () =>
        {
            await using var other = db.CreateContext();
            await other.Scopes.Where(x => x.Id == late.Id)
                .ExecuteUpdateAsync(x => x.SetProperty(scope => scope.CustomerAccountId, account.Id));
        });
        var cascade = TestCustomerScopeCascade.For(context, locks);

        // When — the locks are taken once; the list read under them holds a scope they don't cover
        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => cascade.PurgeBilledScopesAsync(account.Id));
            await transaction.RollbackAsync();
        }

        // Then — the scope locks were taken once, and both scopes are still there for the next run
        Assert.Equal(1, locks.ScopeLocks);
        Assert.NotNull(await ScopeAsync(billed));
        Assert.NotNull(await ScopeAsync(late));
    }

    /// <summary>Bills a scope to the account, from another session, the first time scope locks are taken.</summary>
    private sealed class BillingWhileLocking(IInvariantLocks inner, Func<Task> billMeanwhile) : IInvariantLocks
    {
        public int ScopeLocks { get; private set; }

        public async Task LockAsync(IReadOnlyCollection<long> scopeIds, bool systemAdmins = false)
        {
            if (++ScopeLocks == 1)
            {
                await billMeanwhile();
            }

            await inner.LockAsync(scopeIds, systemAdmins);
        }

        public Task LockCustomerAccountAsync(long customerAccountId) => inner.LockCustomerAccountAsync(customerAccountId);

        public Task LockCustomerAccountsAsync(IReadOnlyCollection<long> customerAccountIds) =>
            inner.LockCustomerAccountsAsync(customerAccountIds);

        public bool HoldsScopeLock(long scopeId) => inner.HoldsScopeLock(scopeId);

        public bool HoldsCustomerAccountLock(long customerAccountId) => inner.HoldsCustomerAccountLock(customerAccountId);

        public bool TookScopeLocks => inner.TookScopeLocks;

        public bool TookCustomerAccountLocks => inner.TookCustomerAccountLocks;
    }
}
