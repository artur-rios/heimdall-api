using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     What a customer account uses against its plan (FR-BI-01, FR-BI-05, FR-BI-06), against real PostgreSQL since
///     the counts are queries: live <c>User</c>s and live Google users of the account's live billed scopes, pooled;
///     never the holder, a co-owner or anyone in an unbilled scope.
/// </summary>
[Collection(nameof(FunctionalCollection))]
public class CustomerLimitsTests(PostgresFixture db)
{
    private static CustomerLimits Limits(AppDbContext context) => new(
        new EfRepository<CustomerAccount, long>(context),
        new EfRepository<Scope, long>(context),
        new EfRepository<Person, long>(context),
        new EfRepository<GoogleUser, long>(context),
        TimeProvider.System);

    private async Task<T> WithLimitsAsync<T>(Func<CustomerLimits, Task<T>> act)
    {
        await using var context = db.CreateContext();
        return await act(Limits(context));
    }

    /// <summary>A plan of the test's own, so a limit is reached without seeding a thousand people.</summary>
    private async Task<long> SmallPlanAsync(int maxScopes, int maxUsers)
    {
        var id = Random.Shared.NextInt64(1_000_000, long.MaxValue);
        await using var context = db.CreateContext();
        context.Plans.Add(new Plan
        {
            Id = id,
            Code = $"test-{id}",
            Name = "Test",
            MaxScopes = maxScopes,
            MaxUsers = maxUsers,
            IsPublic = false
        });
        await context.SaveChangesAsync();
        return id;
    }

    private async Task<CustomerAccount> AccountAsync(
        long? planId = Plan.StarterId, CustomerAccountStatuses status = CustomerAccountStatuses.Active,
        bool complimentary = false, DateTime? until = null, Person? holder = null)
    {
        holder ??= await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        await using var context = db.CreateContext();
        var account = new CustomerAccount
        {
            PersonId = holder.Id,
            PlanId = planId,
            Status = status,
            IsComplimentary = complimentary,
            ComplimentaryUntil = until
        };
        context.CustomerAccounts.Add(account);
        await context.SaveChangesAsync();
        return account;
    }

    private async Task<Scope> BilledScopeAsync(CustomerAccount? account, bool deleted = false)
    {
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { IsDeleted = deleted });
        if (account is null)
        {
            return scope;
        }

        await using var context = db.CreateContext();
        context.Attach(scope);
        scope.CustomerAccountId = account.Id;
        await context.SaveChangesAsync();
        return scope;
    }

    private async Task UserInAsync(Scope scope, bool deleted = false) =>
        await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope, IsDeleted = deleted });

    private async Task GoogleUserInAsync(Scope scope, bool deleted = false)
    {
        await using var context = db.CreateContext();
        context.GoogleUsers.Add(new GoogleUser
        {
            GoogleId = $"g-{Guid.NewGuid():N}",
            Name = "Google",
            Email = $"g-{Guid.NewGuid():N}@test.local",
            ScopeId = scope.Id,
            IsDeleted = deleted
        });
        await context.SaveChangesAsync();
    }

    private async Task OwnerOfAsync(Person person, Scope scope)
    {
        await using var context = db.CreateContext();
        context.ScopeOwners.Add(new ScopeOwner { ScopeId = scope.Id, PersonId = person.Id });
        await context.SaveChangesAsync();
    }

    [FunctionalFact]
    public async Task GivenAnUnbilledScope_WhenChecked_ThenNone()
    {
        // Given
        var scope = await BilledScopeAsync(null);

        // When
        var refusal = await WithLimitsAsync(limits => limits.CheckNewUserAsync(scope.Id));

        // Then
        Assert.Equal(LimitRefusal.None, refusal);
    }

    [FunctionalFact]
    public async Task GivenAnAccountWithNoPlan_WhenChecked_ThenNotActive()
    {
        // Given
        var account = await AccountAsync(planId: null, status: CustomerAccountStatuses.NoPlan);
        var scope = await BilledScopeAsync(account);

        // When
        var user = await WithLimitsAsync(limits => limits.CheckNewUserAsync(scope.Id));
        var newScope = await WithLimitsAsync(limits => limits.CheckNewScopeAsync(account.Id));

        // Then
        Assert.Equal(LimitRefusal.NotActive, user);
        Assert.Equal(LimitRefusal.NotActive, newScope);
    }

    [FunctionalFact]
    public async Task GivenStarterWithOneScope_WhenANewScopeIsChecked_ThenScopeLimitReached()
    {
        // Given
        var account = await AccountAsync();
        await BilledScopeAsync(account);

        // When
        var refusal = await WithLimitsAsync(limits => limits.CheckNewScopeAsync(account.Id));

        // Then
        Assert.Equal(LimitRefusal.ScopeLimitReached, refusal);
    }

    [FunctionalFact]
    public async Task GivenStarterWithASoftDeletedScope_WhenANewScopeIsChecked_ThenNone()
    {
        // Given
        var account = await AccountAsync();
        await BilledScopeAsync(account, deleted: true);

        // When
        var refusal = await WithLimitsAsync(limits => limits.CheckNewScopeAsync(account.Id));

        // Then
        Assert.Equal(LimitRefusal.None, refusal);
    }

    [FunctionalFact]
    public async Task GivenAnAccountAtItsUserLimit_WhenANewUserIsChecked_ThenUserLimitReached()
    {
        // Given — two users across two scopes, on a plan of two
        var account = await AccountAsync(await SmallPlanAsync(maxScopes: 2, maxUsers: 2));
        var first = await BilledScopeAsync(account);
        var second = await BilledScopeAsync(account);
        await UserInAsync(first);
        await GoogleUserInAsync(second);

        // When
        var refusal = await WithLimitsAsync(limits => limits.CheckNewUserAsync(first.Id));

        // Then
        Assert.Equal(LimitRefusal.UserLimitReached, refusal);
    }

    [FunctionalFact]
    public async Task GivenAnAccountBelowItsUserLimit_WhenANewUserIsChecked_ThenNone()
    {
        // Given
        var account = await AccountAsync(await SmallPlanAsync(maxScopes: 1, maxUsers: 2));
        var scope = await BilledScopeAsync(account);
        await UserInAsync(scope);

        // When
        var refusal = await WithLimitsAsync(limits => limits.CheckNewUserAsync(scope.Id));

        // Then
        Assert.Equal(LimitRefusal.None, refusal);
    }

    [FunctionalFact]
    public async Task GivenUsersAcrossTwoScopes_WhenUsageIsRead_ThenTheyArePooled()
    {
        // Given
        var account = await AccountAsync(Plan.GrowthId);
        var first = await BilledScopeAsync(account);
        var second = await BilledScopeAsync(account);
        await UserInAsync(first);
        await UserInAsync(second);
        await GoogleUserInAsync(second);
        await UserInAsync(await BilledScopeAsync(null)); // another tenant's user

        // When
        var usage = await WithLimitsAsync(limits => limits.UsageAsync(account.Id));

        // Then
        Assert.Equal(new CustomerUsage(Scopes: 2, Users: 3), usage);
    }

    [FunctionalFact]
    public async Task GivenADeletedUserAndAGoogleUser_WhenUsageIsRead_ThenOnlyTheLiveOnesCount()
    {
        // Given
        var account = await AccountAsync();
        var scope = await BilledScopeAsync(account);
        await UserInAsync(scope);
        await UserInAsync(scope, deleted: true);
        await GoogleUserInAsync(scope);
        await GoogleUserInAsync(scope, deleted: true);

        // When
        var usage = await WithLimitsAsync(limits => limits.UsageAsync(account.Id));

        // Then
        Assert.Equal(2, usage.Users);
    }

    [FunctionalFact]
    public async Task GivenUsersInASoftDeletedScope_WhenUsageIsRead_ThenNeitherTheScopeNorThemCount()
    {
        // Given
        var account = await AccountAsync(Plan.GrowthId);
        await UserInAsync(await BilledScopeAsync(account, deleted: true));

        // When
        var usage = await WithLimitsAsync(limits => limits.UsageAsync(account.Id));

        // Then
        Assert.Equal(new CustomerUsage(Scopes: 0, Users: 0), usage);
    }

    [FunctionalFact]
    public async Task GivenTheAccountHolderAndACoOwner_WhenUsageIsRead_ThenNeitherCounts()
    {
        // Given
        var holder = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        var account = await AccountAsync(holder: holder);
        var scope = await BilledScopeAsync(account);
        await OwnerOfAsync(holder, scope);
        await OwnerOfAsync(await Seeds.PersonAsync(db, Roles.ScopeAdmin), scope);

        // When
        var usage = await WithLimitsAsync(limits => limits.UsageAsync(account.Id));

        // Then
        Assert.Equal(0, usage.Users);
    }

    [FunctionalFact]
    public async Task GivenPastDue_WhenChecked_ThenPaymentOverdue()
    {
        // Given
        var account = await AccountAsync(status: CustomerAccountStatuses.PastDue);
        var scope = await BilledScopeAsync(account);

        // When
        var user = await WithLimitsAsync(limits => limits.CheckNewUserAsync(scope.Id));
        var newScope = await WithLimitsAsync(limits => limits.CheckNewScopeAsync(account.Id));

        // Then
        Assert.Equal(LimitRefusal.PaymentOverdue, user);
        Assert.Equal(LimitRefusal.PaymentOverdue, newScope);
        Assert.Equal(CustomerAccountMessages.PaymentOverdue, CustomerLimits.OwnerMessage(LimitRefusal.PaymentOverdue));
    }

    [FunctionalFact]
    public async Task GivenALapsedGrant_WhenChecked_ThenPaymentOverdue()
    {
        // Given: an Active free grant whose end has passed, before the pass starts its grace
        var account = await AccountAsync(complimentary: true, until: DateTime.UtcNow.AddHours(-1));
        var scope = await BilledScopeAsync(account);

        // When
        var user = await WithLimitsAsync(limits => limits.CheckNewUserAsync(scope.Id));
        var newScope = await WithLimitsAsync(limits => limits.CheckNewScopeAsync(account.Id));

        // Then
        Assert.Equal(LimitRefusal.PaymentOverdue, user);
        Assert.Equal(LimitRefusal.PaymentOverdue, newScope);
    }

    [FunctionalFact]
    public async Task GivenSuspended_WhenChecked_ThenSuspended()
    {
        // Given
        var account = await AccountAsync(status: CustomerAccountStatuses.Suspended);
        var scope = await BilledScopeAsync(account);

        // When
        var user = await WithLimitsAsync(limits => limits.CheckNewUserAsync(scope.Id));
        var newScope = await WithLimitsAsync(limits => limits.CheckNewScopeAsync(account.Id));

        // Then
        Assert.Equal(LimitRefusal.Suspended, user);
        Assert.Equal(LimitRefusal.Suspended, newScope);
        Assert.Equal(CustomerAccountMessages.AccountSuspended, CustomerLimits.OwnerMessage(LimitRefusal.Suspended));
    }
}
