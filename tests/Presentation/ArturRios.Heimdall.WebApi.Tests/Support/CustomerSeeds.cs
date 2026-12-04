using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.WebApi.Tests.Support;

/// <summary>Customer accounts and billed scopes for the functional tests (FR-BI-01 to FR-BI-06).</summary>
public static class CustomerSeeds
{
    /// <summary>A plan of the test's own, so a limit is reached without seeding a thousand people.</summary>
    public static async Task<long> PlanAsync(PostgresFixture db, int maxScopes, int maxUsers)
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

    /// <summary>A customer account held by a new <c>ScopeAdmin</c>, or by <paramref name="holder" />.</summary>
    public static async Task<CustomerAccount> AccountAsync(
        PostgresFixture db, long? planId = Plan.StarterId, CustomerAccountStatuses status = CustomerAccountStatuses.Active,
        Person? holder = null)
    {
        holder ??= await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        await using var context = db.CreateContext();
        var account = new CustomerAccount { PersonId = holder.Id, PlanId = planId, Status = status };
        context.CustomerAccounts.Add(account);
        await context.SaveChangesAsync();
        return account;
    }

    /// <summary>The person who holds <paramref name="account" />, as stored.</summary>
    public static async Task<Person> HolderAsync(PostgresFixture db, CustomerAccount account)
    {
        await using var context = db.CreateContext();
        return await context.Persons.AsNoTracking().SingleAsync(x => x.Id == account.PersonId);
    }

    /// <summary>A scope billed to <paramref name="account" /> and owned by its holder.</summary>
    public static async Task<Scope> BilledScopeAsync(PostgresFixture db, CustomerAccount account, ScopeOptions? options = null)
    {
        var scope = await Seeds.ScopeAsync(db, options ?? new ScopeOptions());
        await using var context = db.CreateContext();
        context.Attach(scope);
        scope.CustomerAccountId = account.Id;
        context.ScopeOwners.Add(new ScopeOwner { ScopeId = scope.Id, PersonId = account.PersonId!.Value });
        await context.SaveChangesAsync();
        return scope;
    }

    /// <summary>
    ///     A billed scope whose active account's plan allows one user, which one live <c>User</c> already takes.
    /// </summary>
    public static async Task<(Scope Scope, CustomerAccount Account)> ScopeAtUserLimitAsync(
        PostgresFixture db, ScopeOptions? options = null)
    {
        var account = await AccountAsync(db, await PlanAsync(db, maxScopes: 1, maxUsers: 1));
        var scope = await BilledScopeAsync(db, account, options);
        await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        return (scope, account);
    }
}
