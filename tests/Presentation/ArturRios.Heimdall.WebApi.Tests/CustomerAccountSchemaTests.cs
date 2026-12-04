using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     The rules the database holds for customer accounts, against real PostgreSQL: the three seeded plans
///     (FR-BI-01), one account per person, an account kept holderless when its person goes (FR-BI-07), scope names
///     unique without regard to case within each paying account and among unbilled scopes (FR-BI-04), and an
///     invitation's kind and free plan (FR-RI-25).
/// </summary>
[Collection(nameof(FunctionalCollection))]
public class CustomerAccountSchemaTests(PostgresFixture db)
{
    private const string UniqueViolation = "23505";
    private const string CheckViolation = "23514";

    private static string Name() => $"shop-{Guid.NewGuid():N}";

    private async Task<CustomerAccount> SeedAccountAsync(Person? holder = null)
    {
        holder ??= await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        await using var context = db.CreateContext();
        var account = new CustomerAccount
        {
            PersonId = holder.Id,
            PlanId = 1,
            Status = CustomerAccountStatuses.Active
        };
        context.CustomerAccounts.Add(account);
        await context.SaveChangesAsync();
        return account;
    }

    private async Task<Scope> SeedBilledScopeAsync(CustomerAccount? account, string name)
    {
        await using var context = db.CreateContext();
        var scope = new Scope { Name = name, CustomerAccountId = account?.Id };
        context.Scopes.Add(scope);
        await context.SaveChangesAsync();
        return scope;
    }

    private async Task<Exception?> RunAsync(string statement)
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(statement, connection);

        return await Record.ExceptionAsync(() => command.ExecuteNonQueryAsync());
    }

    private static PostgresException Refusal(Exception? failure) =>
        failure as PostgresException ??
        Assert.IsType<PostgresException>(Assert.IsType<DbUpdateException>(failure).InnerException);

    [FunctionalFact]
    public async Task GivenTheMigration_WhenApplied_ThenThreePlansAreSeeded()
    {
        // Given
        await using var context = db.CreateContext();

        // When — the plans the migration seeded; CustomerSeeds.PlanAsync adds "test-" ones to this shared database,
        // and any class that runs first may have
        var plans = await context.Plans.AsNoTracking()
            .Where(x => !x.Code.StartsWith("test-"))
            .OrderBy(x => x.Id)
            .ToListAsync();

        // Then
        Assert.Equal(["starter", "growth", "scale"], plans.Select(x => x.Code));
        Assert.Equal(["Starter", "Growth", "Scale"], plans.Select(x => x.Name));
        Assert.Equal([1, 5, 20], plans.Select(x => x.MaxScopes));
        Assert.Equal([1000, 10000, 50000], plans.Select(x => x.MaxUsers));
        Assert.All(plans, plan => Assert.True(plan.IsPublic));
    }

    [FunctionalFact]
    public async Task GivenAPerson_WhenASecondAccountIsAdded_ThenTheInsertFails()
    {
        // Given
        var holder = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        await SeedAccountAsync(holder);

        // When
        var failure = await Record.ExceptionAsync(() => SeedAccountAsync(holder));

        // Then
        Assert.Equal(UniqueViolation, Refusal(failure).SqlState);
    }

    [FunctionalFact]
    public async Task GivenTwoAccounts_WhenEachHasAScopeNamedShop_ThenBothAreStored()
    {
        // Given
        var name = Name();
        var first = await SeedAccountAsync();
        var second = await SeedAccountAsync();
        await SeedBilledScopeAsync(first, name);

        // When
        var failure = await Record.ExceptionAsync(() => SeedBilledScopeAsync(second, name));

        // Then
        Assert.Null(failure);
    }

    [FunctionalFact]
    public async Task GivenABilledScope_WhenAnUnbilledScopeTakesItsName_ThenBothAreStored()
    {
        // Given
        var name = Name();
        await SeedBilledScopeAsync(await SeedAccountAsync(), name);

        // When
        var failure = await Record.ExceptionAsync(() => SeedBilledScopeAsync(null, name));

        // Then
        Assert.Null(failure);
    }

    [FunctionalFact]
    public async Task GivenOneAccount_WhenTwoScopesDifferOnlyInCase_ThenTheSecondFails()
    {
        // Given
        var name = Name();
        var account = await SeedAccountAsync();
        await SeedBilledScopeAsync(account, name);

        // When
        var failure = await Record.ExceptionAsync(() => SeedBilledScopeAsync(account, name.ToUpperInvariant()));

        // Then
        var refusal = Refusal(failure);
        Assert.Equal(UniqueViolation, refusal.SqlState);
        Assert.Equal("ux_scope_billed_name", refusal.ConstraintName);
    }

    [FunctionalFact]
    public async Task GivenUnbilledScopes_WhenTwoDifferOnlyInCase_ThenTheSecondFails()
    {
        // Given
        var name = Name();
        await SeedBilledScopeAsync(null, name);

        // When
        var failure = await Record.ExceptionAsync(() => SeedBilledScopeAsync(null, name.ToUpperInvariant()));

        // Then
        var refusal = Refusal(failure);
        Assert.Equal(UniqueViolation, refusal.SqlState);
        Assert.Equal("ux_scope_unbilled_name", refusal.ConstraintName);
    }

    [FunctionalFact]
    public async Task GivenAnAccount_WhenItsPersonRowIsDeleted_ThenTheAccountBecomesHolderless()
    {
        // Given — an account still paying for a scope
        var holder = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        var account = await SeedAccountAsync(holder);
        await SeedBilledScopeAsync(account, Name());

        // When
        var failure = await RunAsync($"DELETE FROM heimdall.person WHERE id = {holder.Id}");

        // Then
        Assert.Null(failure);
        await using var context = db.CreateContext();
        var stored = await context.CustomerAccounts.AsNoTracking().SingleAsync(x => x.Id == account.Id);
        Assert.Null(stored.PersonId);
    }

    [FunctionalFact]
    public async Task GivenAnAccountWithAScope_WhenTheAccountIsDeleted_ThenTheDeleteFails()
    {
        // Given
        var account = await SeedAccountAsync();
        await SeedBilledScopeAsync(account, Name());

        // When
        var failure = await RunAsync($"DELETE FROM heimdall.customer_account WHERE id = {account.Id}");

        // Then
        Assert.Equal("23001", Refusal(failure).SqlState); // restrict_violation: ON DELETE RESTRICT
    }

    [FunctionalFact]
    public async Task GivenAHeimdallInvitation_WhenAComplimentaryPlanIsSetOnASystemAdminKind_ThenTheCheckConstraintRefusesIt()
    {
        // When
        var failure = await RunAsync(
            "INSERT INTO heimdall.registration_invitation " +
            "(public_id, email, code_hash, expires_at, kind, complimentary_plan_id) VALUES " +
            $"(gen_random_uuid(), 'a-{Guid.NewGuid():N}@test.local', '{Guid.NewGuid():N}{Guid.NewGuid():N}', " +
            "now() + interval '1 day', 0, 1)");

        // Then
        var refusal = Refusal(failure);
        Assert.Equal(CheckViolation, refusal.SqlState);
        Assert.Equal("ck_registration_invitation_complimentary_customer_only", refusal.ConstraintName);
    }

    [FunctionalFact]
    public async Task GivenACustomerInvitation_WhenAComplimentaryPlanIsSet_ThenItIsStored()
    {
        // When
        var failure = await RunAsync(
            "INSERT INTO heimdall.registration_invitation " +
            "(public_id, email, code_hash, expires_at, kind, complimentary_plan_id, complimentary_until) VALUES " +
            $"(gen_random_uuid(), 'a-{Guid.NewGuid():N}@test.local', '{Guid.NewGuid():N}{Guid.NewGuid():N}', " +
            "now() + interval '1 day', 1, 2, now() + interval '1 year')");

        // Then
        Assert.Null(failure);
    }

    [FunctionalFact]
    public async Task GivenAScopeInvitation_WhenItsKindIsNotScopeUser_ThenTheCheckConstraintRefusesIt()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db);

        // When
        var failure = await RunAsync(
            "INSERT INTO heimdall.registration_invitation (public_id, scope_id, email, code_hash, expires_at, kind) " +
            $"VALUES (gen_random_uuid(), {scope.Id}, 'a-{Guid.NewGuid():N}@test.local', " +
            $"'{Guid.NewGuid():N}{Guid.NewGuid():N}', now() + interval '1 day', 1)");

        // Then
        var refusal = Refusal(failure);
        Assert.Equal(CheckViolation, refusal.SqlState);
        Assert.Equal("ck_registration_invitation_kind_matches_target", refusal.ConstraintName);
    }

    [FunctionalFact]
    public async Task GivenAHeimdallInvitation_WhenItsKindIsScopeUser_ThenTheCheckConstraintRefusesIt()
    {
        // When
        var failure = await RunAsync(
            "INSERT INTO heimdall.registration_invitation (public_id, email, code_hash, expires_at, kind) VALUES " +
            $"(gen_random_uuid(), 'a-{Guid.NewGuid():N}@test.local', '{Guid.NewGuid():N}{Guid.NewGuid():N}', " +
            "now() + interval '1 day', 2)");

        // Then
        Assert.Equal("ck_registration_invitation_kind_matches_target", Refusal(failure).ConstraintName);
    }

    [FunctionalFact]
    public async Task GivenAWaitingListEntry_WhenInvitedAtIsSet_ThenItIsStored()
    {
        // Given
        await using var context = db.CreateContext();
        var now = DateTime.UtcNow;
        var entry = new WaitingListEntry
        {
            Email = $"w-{Guid.NewGuid():N}@test.local",
            ConfirmationTokenHash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}",
            CreatedAt = now,
            LastEmailSentAt = now,
            PrivacyNoticeVersion = "1.5",
            InvitedAt = now
        };

        // When
        context.WaitingListEntries.Add(entry);
        await context.SaveChangesAsync();

        // Then
        await using var reader = db.CreateContext();
        var stored = await reader.WaitingListEntries.AsNoTracking().SingleAsync(x => x.Id == entry.Id);
        Assert.Equal(now, stored.InvitedAt!.Value, TimeSpan.FromMilliseconds(1));
    }
}
