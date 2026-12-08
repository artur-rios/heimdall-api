using System.Net;
using ArturRios.Configuration.Enums;
using ArturRios.Heimdall.Command.Input;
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

// Functional tests for the customer account endpoints (UC-75, UC-80, UC-81): a customer reads their own account,
// its plan, usage and status; a System Admin lists the accounts, opens one for a Scope Admin, and grants or ends a
// free plan. Every write is audited with the account as its target.
[Collection(nameof(FunctionalCollection))]
public class CustomerAccountControllerTests(PostgresFixture db) : WebApiTest<Program>(EnvironmentType.Local)
{
    private const string Route = "/api/customer-accounts";

    private void AsSystemAdmin() => Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

    private async Task<CustomerAccount> ReloadAsync(CustomerAccount account)
    {
        await using var context = db.CreateContext();
        return await context.CustomerAccounts.AsNoTracking().SingleAsync(x => x.Id == account.Id);
    }

    private async Task SetAsync(CustomerAccount account, Action<CustomerAccount> change)
    {
        await using var context = db.CreateContext();
        context.Attach(account);
        change(account);
        await context.SaveChangesAsync();
    }

    private async Task CreatedAsync(CustomerAccount account, DateTime at)
    {
        await using var context = db.CreateContext();
        await context.CustomerAccounts.Where(x => x.Id == account.Id)
            .ExecuteUpdateAsync(x => x.SetProperty(a => a.CreatedAt, at));
    }

    /// <summary>Every account the list holds for <paramref name="status" />, page by page, in its order.</summary>
    private async Task<List<CustomerAccountOutput>> ListAllAsync(string? status = null)
    {
        AsSystemAdmin();
        var all = new List<CustomerAccountOutput>();

        for (var page = 1; ; page++)
        {
            var query = $"{Route}?pageNumber={page}&pageSize=100" + (status is null ? "" : $"&status={status}");
            var response = await Gateway.GetAsync<PaginatedOutput<CustomerAccountOutput>>(query);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var items = response.Body!.Data!.ToList();
            all.AddRange(items);

            if (items.Count < 100)
            {
                return all;
            }
        }
    }

    private async Task<AuditLog?> AuditAsync(string action, Guid target)
    {
        await using var context = db.CreateContext();
        return await context.AuditLogs.AsNoTracking().SingleOrDefaultAsync(a => a.Action == action && a.TargetId == target);
    }

    [FunctionalFact]
    public async Task GivenACustomer_WhenReadingTheirAccount_ThenPlanUsageAndStatus()
    {
        // Given a growth account with one live scope and one User in it
        var account = await CustomerSeeds.AccountAsync(db, Plan.GrowthId);
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        var holder = await CustomerSeeds.HolderAsync(db, account);
        Authorize(TestTokens.For(holder.PublicId, (int)Roles.ScopeAdmin));

        // When
        var response = await Gateway.GetAsync<DataOutput<CustomerAccountOutput?>>("/api/customer-account");

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var output = response.Body!.Data!;
        Assert.Equal(account.PublicId, output.Id);
        Assert.Equal(holder.PublicId, output.PersonId);
        Assert.Equal(holder.Email, output.Email);
        Assert.Equal("active", output.Status);
        Assert.Equal("growth", output.Plan);
        Assert.NotNull(output.PlanName);
        Assert.NotNull(output.MaxScopes);
        Assert.NotNull(output.MaxUsers);
        Assert.Equal(1, output.Scopes);
        Assert.Equal(1, output.Users);
        Assert.False(output.Complimentary);
    }

    [FunctionalFact]
    public async Task GivenAScopeAdminWithoutAccount_WhenReading_Then404()
    {
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        Authorize(TestTokens.For(person.PublicId, (int)Roles.ScopeAdmin));

        var response = await Gateway.GetAsync<DataOutput<CustomerAccountOutput?>>("/api/customer-account");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal([CustomerAccountMessages.NoCustomerAccount], response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenAUser_WhenReading_Then403()
    {
        var person = await Seeds.PersonAsync(db, Roles.User);
        Authorize(TestTokens.For(person.PublicId, (int)Roles.User));

        var response = await Gateway.GetAsync<DataOutput<CustomerAccountOutput?>>("/api/customer-account");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenASystemAdmin_WhenListingByStatusActive_ThenOnlyActiveOldestFirst()
    {
        // Given two active accounts, the first older, and one without a plan
        var older = await CustomerSeeds.AccountAsync(db);
        await CreatedAsync(older, DateTime.UtcNow.AddDays(-2));
        var newer = await CustomerSeeds.AccountAsync(db);
        await CreatedAsync(newer, DateTime.UtcNow.AddDays(-1));
        var none = await CustomerSeeds.AccountAsync(db, planId: null, status: CustomerAccountStatuses.NoPlan);

        // When
        var listed = await ListAllAsync("active");

        // Then
        Assert.All(listed, x => Assert.Equal("active", x.Status));
        var ids = listed.Select(x => x.Id).ToList();
        Assert.True(ids.IndexOf(older.PublicId) >= 0 && ids.IndexOf(older.PublicId) < ids.IndexOf(newer.PublicId));
        Assert.DoesNotContain(none.PublicId, ids);
        Assert.Equal(listed.OrderBy(x => x.CreatedAt).Select(x => x.Id), ids);
    }

    [FunctionalFact]
    public async Task GivenAnUnknownStatus_WhenListing_Then400()
    {
        AsSystemAdmin();

        var response = await Gateway.GetAsync<PaginatedOutput<CustomerAccountOutput>>(
            $"{Route}?pageNumber=1&pageSize=10&status=gold");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal([CustomerAccountMessages.StatusUnknown], response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenALapsedGrant_WhenListed_ThenItShowsPastDue()
    {
        // Given a free plan whose end date passed
        var account = await CustomerSeeds.AccountAsync(db, Plan.ScaleId);
        await SetAsync(account, x =>
        {
            x.IsComplimentary = true;
            x.ComplimentaryUntil = DateTime.UtcNow.AddDays(-1);
        });

        // When
        var listed = await ListAllAsync();
        var activeOnly = await ListAllAsync("active");
        var pastDueOnly = await ListAllAsync("pastDue");

        // Then
        var output = listed.Single(x => x.Id == account.PublicId);
        Assert.Equal("pastDue", output.Status);
        Assert.DoesNotContain(activeOnly, x => x.Id == account.PublicId);
        Assert.Contains(pastDueOnly, x => x.Id == account.PublicId);
    }

    [FunctionalFact]
    public async Task GivenAHolderlessAccount_WhenListed_ThenItHasNoHolderAndNoPlan()
    {
        // Given
        var account = await CustomerSeeds.AccountAsync(db);
        await using (var context = db.CreateContext())
        {
            await context.Persons.Where(x => x.Id == account.PersonId).ExecuteDeleteAsync();
        }

        // When
        var listed = await ListAllAsync();

        // Then
        var output = listed.Single(x => x.Id == account.PublicId);
        Assert.Null(output.PersonId);
        Assert.Null(output.Name);
        Assert.Null(output.Email);
        Assert.Equal("noPlan", output.Status);
    }

    [FunctionalFact]
    public async Task GivenAScopeAdmin_WhenOpeningAnAccountWithGrowth_Then201Active()
    {
        // Given
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        AsSystemAdmin();

        // When
        var response = await Gateway.PostAsync<DataOutput<CustomerAccountCommandOutput?>>(
            Route, new { personId = person.PublicId, plan = "growth" });

        // Then
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Contains(CustomerAccountMessages.AccountOpened, response.Body!.Messages);
        var output = response.Body.Data!;
        Assert.Equal("active", output.Status);
        Assert.Equal("growth", output.Plan);
        Assert.True(output.Complimentary);
        Assert.Equal(person.PublicId, output.PersonId);
        await using var context = db.CreateContext();
        var stored = await context.CustomerAccounts.AsNoTracking().SingleAsync(x => x.PublicId == output.Id);
        Assert.Equal(person.Id, stored.PersonId);
        Assert.Equal(Plan.GrowthId, stored.PlanId);
        Assert.NotNull(await AuditAsync(nameof(OpenCustomerAccountCommand), output.Id));
    }

    [FunctionalFact]
    public async Task GivenAScopeAdmin_WhenOpeningAnAccountWithoutAPlan_Then201NoPlan()
    {
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        AsSystemAdmin();

        var response = await Gateway.PostAsync<DataOutput<CustomerAccountCommandOutput?>>(
            Route, new { personId = person.PublicId });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("noPlan", response.Body!.Data!.Status);
        Assert.False(response.Body.Data.Complimentary);
    }

    [FunctionalFact]
    public async Task GivenAPersonWithAnAccount_WhenOpeningAnother_Then409()
    {
        var account = await CustomerSeeds.AccountAsync(db);
        var holder = await CustomerSeeds.HolderAsync(db, account);
        AsSystemAdmin();

        var response = await Gateway.PostAsync<DataOutput<CustomerAccountCommandOutput?>>(
            Route, new { personId = holder.PublicId, plan = "starter" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal([CustomerAccountMessages.AccountAlreadyExists], response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenAUserRolePerson_WhenOpeningAnAccount_Then400()
    {
        var person = await Seeds.PersonAsync(db, Roles.User);
        AsSystemAdmin();

        var response = await Gateway.PostAsync<DataOutput<CustomerAccountCommandOutput?>>(
            Route, new { personId = person.PublicId, plan = "starter" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal([CustomerAccountMessages.PersonNotScopeAdmin], response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenAnUnknownPerson_WhenOpeningAnAccount_Then404()
    {
        AsSystemAdmin();

        var response = await Gateway.PostAsync<DataOutput<CustomerAccountCommandOutput?>>(
            Route, new { personId = Guid.NewGuid(), plan = "starter" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal([PersonMessages.PersonNotFound], response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenANoPlanAccount_WhenGrantedScaleUntilNextMonth_ThenActiveAndAudited()
    {
        // Given
        var account = await CustomerSeeds.AccountAsync(db, planId: null, status: CustomerAccountStatuses.NoPlan);
        var until = DateTime.UtcNow.AddMonths(1);
        AsSystemAdmin();

        // When
        var response = await Gateway.PutAsync<DataOutput<CustomerAccountCommandOutput?>>(
            $"{Route}/{account.PublicId}/complimentary", new { plan = "scale", until });

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(CustomerAccountMessages.ComplimentaryGranted, response.Body!.Messages);
        Assert.Equal("active", response.Body.Data!.Status);
        Assert.Equal("scale", response.Body.Data.Plan);
        var stored = await ReloadAsync(account);
        Assert.Equal(CustomerAccountStatuses.Active, stored.Status);
        Assert.Equal(Plan.ScaleId, stored.PlanId);
        Assert.True(stored.IsComplimentary);
        Assert.NotNull(stored.ComplimentaryUntil);
        Assert.True(Math.Abs((stored.ComplimentaryUntil!.Value - until).TotalSeconds) < 1);
        var audit = await AuditAsync(nameof(GrantComplimentaryPlanCommand), account.PublicId);
        Assert.NotNull(audit);
        Assert.True(audit.Succeeded);
    }

    [FunctionalFact]
    public async Task GivenAGrant_WhenASystemAdminEndsIt_ThenPastDueWithGraceAndTheNewMessage()
    {
        // Given
        var account = await CustomerSeeds.AccountAsync(db, Plan.GrowthId);
        await SetAsync(account, x => x.IsComplimentary = true);
        AsSystemAdmin();
        var before = DateTime.UtcNow;

        // When
        var response = await Gateway.DeleteAsync<DataOutput<CustomerAccountCommandOutput?>>(
            $"{Route}/{account.PublicId}/complimentary");

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(
            "The free plan was ended. The account has its grace period to choose a plan.", response.Body!.Messages);
        Assert.Equal("pastDue", response.Body.Data!.Status);
        var stored = await ReloadAsync(account);
        Assert.Equal(CustomerAccountStatuses.PastDue, stored.Status);
        Assert.Equal(Plan.GrowthId, stored.PlanId);
        Assert.False(stored.IsComplimentary);
        Assert.Null(stored.ComplimentaryUntil);
        Assert.Equal(LapseCauses.GrantEnded, stored.LapseCause);
        Assert.NotNull(stored.GraceEndsAt);
        Assert.True(stored.GraceEndsAt >= before.AddDays(14).AddMinutes(-1) &&
                    stored.GraceEndsAt <= DateTime.UtcNow.AddDays(14).AddMinutes(1));
        Assert.NotNull(await AuditAsync(nameof(EndComplimentaryPlanCommand), account.PublicId));
    }

    [FunctionalFact]
    public async Task GivenASuspendedAccount_WhenGranted_ThenActiveAndTheLapseCleared()
    {
        // Given
        var account = await CustomerSeeds.AccountAsync(db, Plan.GrowthId, status: CustomerAccountStatuses.Suspended);
        await SetAsync(account, x =>
        {
            x.SuspendedAt = DateTime.UtcNow.AddDays(-3);
            x.DeletionDueAt = DateTime.UtcNow.AddDays(87);
            x.LapseCause = LapseCauses.PaymentFailed;
        });
        AsSystemAdmin();

        // When
        var response = await Gateway.PutAsync<DataOutput<CustomerAccountCommandOutput?>>(
            $"{Route}/{account.PublicId}/complimentary", new { plan = "scale" });

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var stored = await ReloadAsync(account);
        Assert.Equal(CustomerAccountStatuses.Active, stored.Status);
        Assert.Equal(Plan.ScaleId, stored.PlanId);
        Assert.Null(stored.SuspendedAt);
        Assert.Null(stored.DeletionDueAt);
        Assert.Null(stored.GraceEndsAt);
        Assert.Null(stored.LapseCause);
    }

    [FunctionalFact]
    public async Task GivenNoGrant_WhenEnded_Then409()
    {
        var account = await CustomerSeeds.AccountAsync(db);
        AsSystemAdmin();

        var response = await Gateway.DeleteAsync<DataOutput<CustomerAccountCommandOutput?>>(
            $"{Route}/{account.PublicId}/complimentary");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal([CustomerAccountMessages.NoComplimentaryPlan], response.Body!.Errors);
        Assert.Equal(CustomerAccountStatuses.Active, (await ReloadAsync(account)).Status);
    }

    [FunctionalFact]
    public async Task GivenAnUnknownAccount_WhenGranted_Then404()
    {
        AsSystemAdmin();

        var response = await Gateway.PutAsync<DataOutput<CustomerAccountCommandOutput?>>(
            $"{Route}/{Guid.NewGuid()}/complimentary", new { plan = "scale" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal([CustomerAccountMessages.AccountNotFound], response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenAPastUntil_WhenGranted_Then400()
    {
        var account = await CustomerSeeds.AccountAsync(db, planId: null, status: CustomerAccountStatuses.NoPlan);
        AsSystemAdmin();

        var response = await Gateway.PutAsync<DataOutput<CustomerAccountCommandOutput?>>(
            $"{Route}/{account.PublicId}/complimentary", new { plan = "scale", until = DateTime.UtcNow.AddDays(-1) });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal([CustomerAccountMessages.UntilInPast], response.Body!.Errors);
        Assert.Equal(CustomerAccountStatuses.NoPlan, (await ReloadAsync(account)).Status);
    }

    [FunctionalFact]
    public async Task GivenAnUnknownPlan_WhenGranted_Then400()
    {
        var account = await CustomerSeeds.AccountAsync(db, planId: null, status: CustomerAccountStatuses.NoPlan);
        AsSystemAdmin();

        var response = await Gateway.PutAsync<DataOutput<CustomerAccountCommandOutput?>>(
            $"{Route}/{account.PublicId}/complimentary", new { plan = "platinum" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal([CustomerAccountMessages.PlanUnknown], response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenAScopeAdmin_WhenGranting_Then403()
    {
        var account = await CustomerSeeds.AccountAsync(db, planId: null, status: CustomerAccountStatuses.NoPlan);
        var holder = await CustomerSeeds.HolderAsync(db, account);
        Authorize(TestTokens.For(holder.PublicId, (int)Roles.ScopeAdmin));

        var response = await Gateway.PutAsync<DataOutput<CustomerAccountCommandOutput?>>(
            $"{Route}/{account.PublicId}/complimentary", new { plan = "scale" });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(CustomerAccountStatuses.NoPlan, (await ReloadAsync(account)).Status);
    }

    [FunctionalFact]
    public async Task GivenAHolderlessAccount_WhenGranted_Then409()
    {
        // Given — AF-80c: a grant would never bring it into force; its scopes move instead (UC-82)
        var account = await CustomerSeeds.AccountAsync(db, planId: null, status: CustomerAccountStatuses.NoPlan);
        await using (var context = db.CreateContext())
        {
            await context.Persons.Where(x => x.Id == account.PersonId).ExecuteDeleteAsync();
        }

        AsSystemAdmin();

        // When
        var response = await Gateway.PutAsync<DataOutput<CustomerAccountCommandOutput?>>(
            $"{Route}/{account.PublicId}/complimentary", new { plan = "scale" });

        // Then
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal([CustomerAccountMessages.AccountHolderless], response.Body!.Errors);
        Assert.Equal(CustomerAccountStatuses.NoPlan, (await ReloadAsync(account)).Status);
    }

    [FunctionalFact]
    public async Task GivenAHolderlessAccountWithAGrant_WhenEnded_Then409()
    {
        // Given
        var account = await CustomerSeeds.AccountAsync(db, Plan.GrowthId);
        await SetAsync(account, x => x.IsComplimentary = true);
        await using (var context = db.CreateContext())
        {
            await context.Persons.Where(x => x.Id == account.PersonId).ExecuteDeleteAsync();
        }

        AsSystemAdmin();

        // When
        var response = await Gateway.DeleteAsync<DataOutput<CustomerAccountCommandOutput?>>(
            $"{Route}/{account.PublicId}/complimentary");

        // Then
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal([CustomerAccountMessages.AccountHolderless], response.Body!.Errors);
    }

    // AF-80c: a holder logically deleted, or suspended for their erasure, left the account's scopes frozen; a grant
    // would put it back in force for a person who is gone. Its scopes move instead (UC-82).
    [FunctionalFact]
    public async Task GivenAnAccountWhoseHolderIsLogicallyDeleted_WhenGranted_Then409()
    {
        // Given
        var account = await CustomerSeeds.AccountAsync(db, planId: null, status: CustomerAccountStatuses.NoPlan);
        await using (var context = db.CreateContext())
        {
            await context.Persons.Where(x => x.Id == account.PersonId)
                .ExecuteUpdateAsync(x => x.SetProperty(p => p.IsDeleted, true));
        }

        AsSystemAdmin();

        // When
        var response = await Gateway.PutAsync<DataOutput<CustomerAccountCommandOutput?>>(
            $"{Route}/{account.PublicId}/complimentary", new { plan = "scale" });

        // Then
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal([CustomerAccountMessages.AccountFrozen], response.Body!.Errors);
        Assert.Equal(CustomerAccountStatuses.NoPlan, (await ReloadAsync(account)).Status);
    }

    // A date with no offset — what a datetime-local input sends — is taken as UTC, as the API's other instants are.
    [FunctionalFact]
    public async Task GivenAnEndWithNoOffset_WhenGranted_ThenItIsStoredAsUtc()
    {
        // Given
        var account = await CustomerSeeds.AccountAsync(db, planId: null, status: CustomerAccountStatuses.NoPlan);
        AsSystemAdmin();

        // When
        var response = await Gateway.PutAsync<DataOutput<CustomerAccountCommandOutput?>>(
            $"{Route}/{account.PublicId}/complimentary", new { plan = "scale", until = "2099-01-31T23:59:59" });

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new DateTime(2099, 1, 31, 23, 59, 59, DateTimeKind.Utc),
            (await ReloadAsync(account)).ComplimentaryUntil!.Value.ToUniversalTime());
    }

    // AF-80g: while the provider still bills the account — here past due, the provider retrying the card — a grant
    // would leave the customer charged on a free plan; the customer cancels first.
    [FunctionalFact]
    public async Task GivenAPastDueAccountWithItsSubscription_WhenGranted_Then409AndTheAccountIsUnchanged()
    {
        // Given
        var account = await CustomerSeeds.AccountAsync(db, Plan.GrowthId, CustomerAccountStatuses.PastDue);
        var subscription = $"sub_{Guid.NewGuid():N}";
        var graceEndsAt = DateTime.UtcNow.AddDays(5);
        await SetAsync(account, x =>
        {
            x.BillingSubscriptionId = subscription;
            x.BillingCustomerId = "ctm_grant";
            x.BillingProvider = "fake";
            x.BillingCycle = BillingCycles.Monthly;
            x.GraceEndsAt = graceEndsAt;
            x.LapseCause = LapseCauses.PaymentFailed;
        });
        AsSystemAdmin();

        // When
        var response = await Gateway.PutAsync<DataOutput<CustomerAccountCommandOutput?>>(
            $"{Route}/{account.PublicId}/complimentary", new { plan = "scale" });

        // Then
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(
            ["This account has a subscription. The customer cancels it first, at Billing."], response.Body!.Errors);
        var stored = await ReloadAsync(account);
        Assert.Equal(CustomerAccountStatuses.PastDue, stored.Status);
        Assert.Equal(Plan.GrowthId, stored.PlanId);
        Assert.False(stored.IsComplimentary);
        Assert.Equal(subscription, stored.BillingSubscriptionId);
        Assert.Equal(BillingCycles.Monthly, stored.BillingCycle);
        Assert.Equal(graceEndsAt, stored.GraceEndsAt!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Equal(LapseCauses.PaymentFailed, stored.LapseCause);
    }

    // G1: a grant and its ending take the account's row lock, as the provider's webhook and the billing pass do, and
    // decide on what they read under it, so neither writes back what another committed while they waited.
    [FunctionalFact]
    public async Task GivenTheAccountsRowHeld_WhenGranted_ThenTheGrantWaitsAndKeepsWhatTheHolderCommitted()
    {
        // Given — a past-due paid account; the provider's canceled event holds its row
        var account = await CustomerSeeds.AccountAsync(db, Plan.GrowthId, CustomerAccountStatuses.PastDue);
        var graceEndsAt = DateTime.UtcNow.AddDays(5);
        await SetAsync(account, x =>
        {
            x.BillingSubscriptionId = $"sub_{Guid.NewGuid():N}";
            x.BillingCustomerId = "ctm_grant";
            x.BillingProvider = "fake";
            x.BillingCycle = BillingCycles.Monthly;
            x.GraceEndsAt = graceEndsAt;
            x.LapseCause = LapseCauses.PaymentFailed;
        });
        AsSystemAdmin();
        var (webhook, transaction, holderPid) = await LockWaits.HoldAccountLockAsync(db, account.Id);
        Task<HttpOutput<DataOutput<CustomerAccountCommandOutput?>?>> grant;

        await using (webhook)
        await using (transaction)
        {
            grant = Gateway.PutAsync<DataOutput<CustomerAccountCommandOutput?>>(
                $"{Route}/{account.PublicId}/complimentary", new { plan = "scale" });
            await LockWaits.WaitForLockWaitersAsync(db, holderPid, 1, grant);

            // When — the event forgets the subscription and commits
            await webhook.CustomerAccounts.Where(x => x.Id == account.Id).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.BillingSubscriptionId, (string?)null)
                .SetProperty(x => x.BillingCycle, (BillingCycles?)null));
            await transaction.CommitAsync();
        }

        var response = await grant.WaitAsync(TimeSpan.FromSeconds(30));

        // Then — the grant read the account under its lock: the subscription stays forgotten
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("active", response.Body!.Data!.Status);
        var stored = await ReloadAsync(account);
        Assert.Equal(CustomerAccountStatuses.Active, stored.Status);
        Assert.Equal(Plan.ScaleId, stored.PlanId);
        Assert.True(stored.IsComplimentary);
        Assert.Null(stored.BillingSubscriptionId);
        Assert.Null(stored.BillingCycle);
        Assert.Null(stored.GraceEndsAt);
    }

    [FunctionalFact]
    public async Task GivenTheAccountsRowHeld_WhenTheGrantIsEnded_ThenTheEndWaitsAndReadsWhatTheHolderCommitted()
    {
        // Given — a free grant; the billing pass, ending it as it lapsed, holds its row
        var account = await CustomerSeeds.AccountAsync(db, Plan.GrowthId);
        await SetAsync(account, x => x.IsComplimentary = true);
        var graceEndsAt = DateTime.UtcNow.AddDays(3);
        AsSystemAdmin();
        var (pass, transaction, holderPid) = await LockWaits.HoldAccountLockAsync(db, account.Id);
        Task<HttpOutput<DataOutput<CustomerAccountCommandOutput?>?>> end;

        await using (pass)
        await using (transaction)
        {
            end = Gateway.DeleteAsync<DataOutput<CustomerAccountCommandOutput?>>(
                $"{Route}/{account.PublicId}/complimentary");
            await LockWaits.WaitForLockWaitersAsync(db, holderPid, 1, end);

            // When — the pass ends the grant, starting its grace, and commits
            await pass.CustomerAccounts.Where(x => x.Id == account.Id).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.IsComplimentary, false)
                .SetProperty(x => x.Status, CustomerAccountStatuses.PastDue)
                .SetProperty(x => x.GraceEndsAt, graceEndsAt)
                .SetProperty(x => x.LapseCause, LapseCauses.GrantEnded));
            await transaction.CommitAsync();
        }

        var response = await end.WaitAsync(TimeSpan.FromSeconds(30));

        // Then — the end read the account under its lock: no grant is left to end, and the pass's grace stands
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal([CustomerAccountMessages.NoComplimentaryPlan], response.Body!.Errors);
        var stored = await ReloadAsync(account);
        Assert.Equal(CustomerAccountStatuses.PastDue, stored.Status);
        Assert.False(stored.IsComplimentary);
        Assert.Equal(graceEndsAt, stored.GraceEndsAt!.Value, TimeSpan.FromMilliseconds(1));
    }

    [FunctionalFact]
    public async Task GivenAnEndWithNoOffset_WhenOpeningAnAccount_ThenItIsStoredAsUtc()
    {
        // Given
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        AsSystemAdmin();

        // When
        var response = await Gateway.PostAsync<DataOutput<CustomerAccountCommandOutput?>>(
            Route, new { personId = person.PublicId, plan = "growth", until = "2099-01-31T23:59:59" });

        // Then
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        await using var context = db.CreateContext();
        var stored = await context.CustomerAccounts.AsNoTracking().SingleAsync(x => x.PersonId == person.Id);
        Assert.Equal(new DateTime(2099, 1, 31, 23, 59, 59, DateTimeKind.Utc), stored.ComplimentaryUntil!.Value.ToUniversalTime());
    }

    [FunctionalFact]
    public async Task GivenASubscribedAccount_WhenRead_ThenCycleAndPeriodAndSubscribedAreAnswered()
    {
        // Given
        var account = await CustomerSeeds.AccountAsync(db, Plan.GrowthId);
        var periodEnd = DateTime.UtcNow.AddDays(20);
        var graceEnd = DateTime.UtcNow.AddDays(5);
        await SetAsync(account, x =>
        {
            x.BillingSubscriptionId = $"sub_{Guid.NewGuid():N}";
            x.BillingCycle = BillingCycles.Yearly;
            x.CurrentPeriodEndsAt = periodEnd;
            x.GraceEndsAt = graceEnd;
        });
        var holder = await CustomerSeeds.HolderAsync(db, account);
        Authorize(TestTokens.For(holder.PublicId, (int)Roles.ScopeAdmin));

        // When
        var mine = await Gateway.GetAsync<DataOutput<CustomerAccountOutput?>>("/api/customer-account");
        var listed = (await ListAllAsync()).Single(x => x.Id == account.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.OK, mine.StatusCode);
        foreach (var output in new[] { mine.Body!.Data!, listed })
        {
            Assert.Equal("yearly", output.BillingCycle);
            Assert.True(output.Subscribed);
            Assert.NotNull(output.CurrentPeriodEndsAt);
            Assert.Equal(periodEnd, output.CurrentPeriodEndsAt!.Value, TimeSpan.FromSeconds(1));
            Assert.NotNull(output.GraceEndsAt);
            Assert.Equal(graceEnd, output.GraceEndsAt!.Value, TimeSpan.FromSeconds(1));
        }
    }

    [FunctionalFact]
    public async Task GivenAnAccountWithoutASubscription_WhenRead_ThenNotSubscribedAndNoCycle()
    {
        // Given
        var account = await CustomerSeeds.AccountAsync(db, Plan.GrowthId);
        var holder = await CustomerSeeds.HolderAsync(db, account);
        Authorize(TestTokens.For(holder.PublicId, (int)Roles.ScopeAdmin));

        // When
        var response = await Gateway.GetAsync<DataOutput<CustomerAccountOutput?>>("/api/customer-account");

        // Then
        var output = response.Body!.Data!;
        Assert.False(output.Subscribed);
        Assert.Null(output.BillingCycle);
        Assert.Null(output.CurrentPeriodEndsAt);
        Assert.Null(output.GraceEndsAt);
    }

    [FunctionalFact]
    public async Task GivenASuspendedAccount_WhenRead_ThenSuspendedAtDeletionDueAtAndCauseAreAnswered()
    {
        // Given
        var account = await CustomerSeeds.AccountAsync(db, Plan.GrowthId);
        var suspendedAt = DateTime.UtcNow.AddDays(-2);
        var deletionDue = DateTime.UtcNow.AddDays(28);
        await SetAsync(account, x =>
        {
            x.Status = CustomerAccountStatuses.Suspended;
            x.SuspendedAt = suspendedAt;
            x.DeletionDueAt = deletionDue;
            x.LapseCause = LapseCauses.SubscriptionEnded;
        });
        var holder = await CustomerSeeds.HolderAsync(db, account);
        Authorize(TestTokens.For(holder.PublicId, (int)Roles.ScopeAdmin));

        // When
        var mine = await Gateway.GetAsync<DataOutput<CustomerAccountOutput?>>("/api/customer-account");
        var listed = (await ListAllAsync()).Single(x => x.Id == account.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.OK, mine.StatusCode);
        foreach (var output in new[] { mine.Body!.Data!, listed })
        {
            Assert.Equal("suspended", output.Status);
            Assert.Equal(suspendedAt, output.SuspendedAt!.Value, TimeSpan.FromSeconds(1));
            Assert.Equal(deletionDue, output.DeletionDueAt!.Value, TimeSpan.FromSeconds(1));
            Assert.Equal("subscriptionEnded", output.LapseCause);
        }
    }

    [FunctionalFact]
    public async Task GivenAPastDueAccount_WhenListed_ThenItsCauseIsAnswered()
    {
        // Given
        var account = await CustomerSeeds.AccountAsync(db, Plan.GrowthId);
        await SetAsync(account, x =>
        {
            x.Status = CustomerAccountStatuses.PastDue;
            x.GraceEndsAt = DateTime.UtcNow.AddDays(5);
            x.LapseCause = LapseCauses.PaymentFailed;
        });

        // When
        var listed = (await ListAllAsync()).Single(x => x.Id == account.PublicId);

        // Then
        Assert.Equal("pastDue", listed.Status);
        Assert.Equal("paymentFailed", listed.LapseCause);
        Assert.Null(listed.SuspendedAt);
        Assert.Null(listed.DeletionDueAt);
    }

    [FunctionalFact]
    public async Task GivenAnAccountWithoutALapse_WhenListed_ThenNoLapseIsAnswered()
    {
        // Given
        var account = await CustomerSeeds.AccountAsync(db, Plan.GrowthId);

        // When
        var listed = (await ListAllAsync()).Single(x => x.Id == account.PublicId);

        // Then
        Assert.Null(listed.LapseCause);
        Assert.Null(listed.SuspendedAt);
        Assert.Null(listed.DeletionDueAt);
    }
}
