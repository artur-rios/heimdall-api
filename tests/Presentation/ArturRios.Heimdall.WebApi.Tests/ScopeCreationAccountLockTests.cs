using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Input.Validation;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Data.Persistence;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     A customer's new scope (UC-01, FR-BI-04, FR-BI-06) beside a writer that holds the account's row lock and
///     decides on the account's holder or scopes (#393), against the real database and as the runtime login. The
///     creation read the account, its holder and the plan's limit, and then inserted, with no lock of its own: the
///     insert's foreign key waited for the account's row, and then wrote what had been decided before the wait. A
///     holder's logical deletion (UC-09) left a live scope of a deleted holder under an account with no plan, which
///     the deletion was meant to take with it (FR-BI-07); a hard deletion (UC-10) was answered as a broken foreign
///     key; two creations at once both passed the plan's limit.
/// </summary>
/// <remarks>
///     The overlap is made, not hoped for, with the interceptors of <see cref="LockOrderTests" />: the first request
///     is held inside its transaction (<see cref="PauseAfter" />), the second is started and runs until PostgreSQL
///     reports it waiting on a lock or until it finishes, and then the first goes on.
/// </remarks>
[Collection(nameof(FunctionalCollection))]
public class ScopeCreationAccountLockTests(PostgresFixture db)
{
    private const string AccountLock = "SELECT 1 FROM heimdall.customer_account";

    [FunctionalFact]
    public async Task GivenAHoldersLogicalDeletionHoldingTheirAccount_WhenTheHolderCreatesAScope_ThenItIsRefusedAndNoLiveScopeIsLeft()
    {
        // Given a customer in force, and their logical deletion (UC-09) held once it has locked their account
        var account = await CustomerSeeds.AccountAsync(db, Plan.GrowthId);
        var holder = await CustomerSeeds.HolderAsync(db, account);
        var owned = await CustomerSeeds.BilledScopeAsync(db, account);
        var hold = new PauseAfter(AccountLock);
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the holder creates a scope before the deletion has written anything
        var (deletion, creation, waited) = await LockWaits.OverlapAsync(
            db,
            hold,
            () => DeletePerson(held).HandleAsync(new DeletePersonCommand
            {
                Id = holder.PublicId,
                ActingRole = (int)Roles.SystemAdmin,
                ActingPersonId = Guid.NewGuid()
            }),
            other,
            () => CreateScope(other).HandleAsync(Creation(holder)));

        // Then the holder is deleted with every scope they alone owned, and the creation, which waited for the
        // deletion, is answered as for a caller who holds no account (AF-01c): no live scope is left behind
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        Assert.True(
            (await LiveScopesAsync(account)).Count == 0,
            "A live scope was left to a deleted holder, billed to an account with no plan.");
        Assert.True(waited, "The creation never waited for the account's row.");
        Assert.Equal([CustomerAccountMessages.NotAccountHolder], creation.Errors);
        Assert.True(await IsDeletedAsync(owned));
        Assert.Equal(1, await ScopeCountAsync(account));
    }

    [FunctionalFact]
    public async Task GivenAScopeCreationNotYetCommitted_WhenTheHolderIsLogicallyDeleted_ThenTheDeletionWaitsAndARetryTakesTheNewScope()
    {
        // Given a customer in force, and their creation of a scope held once the scope is inserted
        var account = await CustomerSeeds.AccountAsync(db, Plan.GrowthId);
        var holder = await CustomerSeeds.HolderAsync(db, account);
        var hold = new PauseAfter("INSERT INTO heimdall.scope");
        await using var held = Runtime(hold);
        await using var other = Runtime();
        var deletionOf = new DeletePersonCommand
        {
            Id = holder.PublicId,
            ActingRole = (int)Roles.SystemAdmin,
            ActingPersonId = Guid.NewGuid()
        };
        var otherPid = await LockWaits.OpenAndGetPidAsync(other);
        var creationRun = CreateScope(held).HandleAsync(Creation(holder));
        await Task.WhenAny(hold.Reached, creationRun).WaitAsync(TimeSpan.FromSeconds(30));

        // When the holder is logically deleted (UC-09) before the creation commits
        var deletionRun = DeletePerson(other).HandleAsync(deletionOf);
        var waited = await LockWaits.WaitUntilBlockedOrDoneAsync(db, otherPid, deletionRun);
        hold.Resume();
        var creation = await creationRun;
        var refusal = await deletionRun;

        // Then the scope was created, and the deletion, which waited for it on the account's row, found a scope
        // of the holder's that it had not locked: it refuses itself whole, as for any ownership gained after its
        // locks (LockedPerson), and nothing of it is kept. The refusal is the data store's "temporarily
        // unavailable", which the request is answered 503 for (#402, HolderDeletionRaceTests): it was an exception
        Assert.True(creation.Success, string.Join(" | ", creation.Errors));
        Assert.True(waited, "The deletion never waited for the account's row.");
        Assert.Equal([RelationalErrors.TransientMessage], refusal.Errors);
        Assert.Single(await LiveScopesAsync(account));
        Assert.False(await IsDeletedAsync(holder));

        // And sent again, it takes the new scope with the holder: no live scope is left behind
        await using var again = Runtime();
        var retry = await DeletePerson(again).HandleAsync(deletionOf);

        Assert.True(retry.Success, string.Join(" | ", retry.Errors));
        Assert.True(await IsDeletedAsync(holder));
        Assert.True((await LiveScopesAsync(account)).Count == 0, "A live scope was left to a deleted holder.");
        Assert.Equal(1, await ScopeCountAsync(account));
    }

    [FunctionalTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenAHoldersHardDeletionHoldingTheirAccount_WhenTheHolderCreatesAScope_ThenItIsRefusedAsForNoAccount(
        bool accountKeptHolderless)
    {
        // Given a customer in force, whose account their hard deletion (UC-10) deletes, or leaves holderless when
        // a scope billed to it has another owner (FR-BI-07), and that deletion held once it has locked the account
        var account = await CustomerSeeds.AccountAsync(db, Plan.GrowthId);
        var holder = await CustomerSeeds.HolderAsync(db, account);

        if (accountKeptHolderless)
        {
            var shared = await CustomerSeeds.BilledScopeAsync(db, account);
            await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [shared] });
        }

        var hold = new PauseAfter(AccountLock);
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the holder creates a scope before the deletion has removed anything
        var (deletion, creation, waited) = await LockWaits.OverlapAsync(
            db,
            hold,
            () => HardDeletePerson(held).HandleAsync(
                new HardDeletePersonCommand { Id = holder.PublicId, ActingPersonId = Guid.NewGuid() }),
            other,
            () => CreateScope(other).HandleAsync(Creation(holder)));

        // Then the holder is gone, and the creation, which waited for the deletion, is answered as for a caller
        // who holds no account (AF-01c), not as a write that broke a foreign key
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        Assert.True(waited, "The creation never waited for the account's row.");
        Assert.Equal([CustomerAccountMessages.NotAccountHolder], creation.Errors);
        Assert.Equal(accountKeptHolderless, await AccountExistsAsync(account));
        Assert.Equal(accountKeptHolderless ? 1 : 0, await ScopeCountAsync(account));
    }

    [FunctionalFact]
    public async Task GivenAnAccountWithRoomForOneScope_WhenTwoAreCreatedAtOnce_ThenTheSecondIsRefusedAtTheLimit()
    {
        // Given a customer whose plan allows one scope, and a creation held once it has counted the account's scopes
        var account = await CustomerSeeds.AccountAsync(db, await CustomerSeeds.PlanAsync(db, maxScopes: 1, maxUsers: 10));
        var holder = await CustomerSeeds.HolderAsync(db, account);
        var hold = new PauseAfter("SELECT count(*)", "FROM heimdall.scope");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the holder creates another scope before the first is inserted
        var (first, second, waited) = await LockWaits.OverlapAsync(
            db,
            hold,
            () => CreateScope(held).HandleAsync(Creation(holder)),
            other,
            () => CreateScope(other).HandleAsync(Creation(holder)));

        // Then the second waited for the first and counted its scope: the account holds its plan's one scope
        var live = await LiveScopesAsync(account);
        Assert.True(live.Count == 1, $"The account holds {live.Count} live scopes on a plan of one.");
        Assert.True(first.Success, string.Join(" | ", first.Errors));
        Assert.True(waited, "The second creation never waited for the account's row.");
        Assert.Equal([CustomerAccountMessages.ScopeLimitReached], second.Errors);
    }

    [FunctionalFact]
    public async Task GivenAnAccountSuspendedByAWriterHoldingItsLock_WhenTheHolderCreatesAScope_ThenItWaitsAndIsRefusedAsSuspended()
    {
        // Given a customer in force, and a writer that holds the account's row lock, as the provider's webhook
        // or the billing pass does, and has suspended the account without committing yet
        var account = await CustomerSeeds.AccountAsync(db, Plan.GrowthId);
        var holder = await CustomerSeeds.HolderAsync(db, account);
        var (writer, transaction, _) = await LockWaits.HoldAccountLockAsync(db, account.Id);
        await using var other = Runtime();
        var pid = await LockWaits.OpenAndGetPidAsync(other);

        await using (writer)
        await using (transaction)
        {
            await writer.CustomerAccounts.Where(x => x.Id == account.Id).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.Status, CustomerAccountStatuses.Suspended)
                .SetProperty(x => x.SuspendedAt, DateTime.UtcNow)
                .SetProperty(x => x.DeletionDueAt, DateTime.UtcNow.AddDays(90)));

            // When the holder creates a scope, and the writer commits while the creation waits
            var run = CreateScope(other).HandleAsync(Creation(holder));
            var waited = await LockWaits.WaitUntilBlockedOrDoneAsync(db, pid, run);
            await transaction.CommitAsync();
            var creation = await run;

            // Then the creation decided on the account as the writer committed it (AF-01g)
            Assert.True(waited, "The creation never waited for the account's row.");
            Assert.Equal([CustomerAccountMessages.AccountSuspended], creation.Errors);
            Assert.Equal(0, await ScopeCountAsync(account));
        }
    }

    [FunctionalFact]
    public async Task GivenACustomersAccountLockHeld_WhenASystemAdminCreatesAnUnbilledScope_ThenItDoesNotWait()
    {
        // Given an account's row lock held by another writer
        var account = await CustomerSeeds.AccountAsync(db);
        var owner = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        var (writer, transaction, _) = await LockWaits.HoldAccountLockAsync(db, account.Id);
        await using var other = Runtime();
        var pid = await LockWaits.OpenAndGetPidAsync(other);

        await using (writer)
        await using (transaction)
        {
            // When a System Admin creates a scope, which no account pays for
            var run = CreateScope(other).HandleAsync(new CreateScopeCommand
            {
                Name = $"unbilled-{Guid.NewGuid():N}",
                OwnerIds = [owner.PublicId],
                ActingRole = (int)Roles.SystemAdmin,
                ActingPersonId = Guid.NewGuid()
            });
            var waited = await LockWaits.WaitUntilBlockedOrDoneAsync(db, pid, run);
            var creation = await run;

            // Then it takes no account's lock
            Assert.False(waited, "An unbilled scope's creation waited for a lock.");
            Assert.True(creation.Success, string.Join(" | ", creation.Errors));
        }
    }

    [FunctionalTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenAHoldersHardDeletionHoldingTheirAccount_WhenTheHolderPostsAScope_ThenItAnswers403(
        bool accountKeptHolderless)
    {
        // Given a customer in force and signed in, and their hard deletion by a System Admin (UC-10), sent through
        // HTTP and held once it has locked their account
        var account = await CustomerSeeds.AccountAsync(db, Plan.GrowthId);
        var holder = await CustomerSeeds.HolderAsync(db, account);

        if (accountKeptHolderless)
        {
            var shared = await CustomerSeeds.BilledScopeAsync(db, account);
            await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [shared] });
        }

        var asHolder = TestTokens.For(holder.PublicId, (int)Roles.ScopeAdmin);
        var hold = new PauseAfter(AccountLock);
        using var host = WebApiHost<Program>.Start(new WebApiHostOptions
        {
            EnvironmentName = "local",
            ConfigureServices = services =>
                services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(hold))
        });
        var deletion = SendAsync(
            host, HttpMethod.Delete, $"/api/persons/{holder.PublicId}/hard", TestTokens.ForRole((int)Roles.SystemAdmin));
        await Task.WhenAny(hold.Reached, deletion).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(hold.Reached.IsCompleted, "The deletion ended before it locked the account.");

        // When the holder posts a scope, which waits for the deletion, and the deletion goes on
        var creation = SendAsync(
            host, HttpMethod.Post, "/api/scopes", asHolder, new { name = $"shop-{Guid.NewGuid():N}" });
        await LockWaits.WaitForLockWaitersAsync(db, hold.Pid, 1, creation);
        hold.Resume();
        using var deleted = await deletion;
        using var refused = await creation;

        // Then the deletion went through, and the creation is answered as AF-01c answers a Scope Admin who holds
        // no account: 403, and not a conflict or a server error for the foreign key the insert would have broken
        var body = await refused.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.True(HttpStatusCode.Forbidden == refused.StatusCode, $"{(int)refused.StatusCode}: {body}");
        Assert.Contains(CustomerAccountMessages.NotAccountHolder, body);
        Assert.Equal(accountKeptHolderless ? 1 : 0, await ScopeCountAsync(account));
    }

    private static async Task<HttpResponseMessage> SendAsync(
        WebApiHost<Program> host, HttpMethod method, string route, string token, object? body = null)
    {
        using var request = new HttpRequestMessage(method, route);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return await host.Client.SendAsync(request);
    }

    private static CreateScopeCommand Creation(Person holder) => new()
    {
        Name = $"shop-{Guid.NewGuid():N}",
        ActingRole = (int)Roles.ScopeAdmin,
        ActingPersonId = holder.PublicId
    };

    /// <summary>The scopes billed to the account that are not logically deleted.</summary>
    private async Task<List<long>> LiveScopesAsync(CustomerAccount account)
    {
        await using var context = db.CreateContext();
        return await context.Scopes.IgnoreQueryFilters()
            .Where(x => x.CustomerAccountId == account.Id && !x.IsDeleted)
            .Select(x => x.Id)
            .ToListAsync();
    }

    private async Task<int> ScopeCountAsync(CustomerAccount account)
    {
        await using var context = db.CreateContext();
        return await context.Scopes.IgnoreQueryFilters().CountAsync(x => x.CustomerAccountId == account.Id);
    }

    private async Task<bool> IsDeletedAsync(Scope scope)
    {
        await using var context = db.CreateContext();
        return await context.Scopes.IgnoreQueryFilters().Where(x => x.Id == scope.Id).Select(x => x.IsDeleted).SingleAsync();
    }

    private async Task<bool> IsDeletedAsync(Person person)
    {
        await using var context = db.CreateContext();
        return await context.Persons.IgnoreQueryFilters().Where(x => x.Id == person.Id).Select(x => x.IsDeleted).SingleAsync();
    }

    private async Task<bool> AccountExistsAsync(CustomerAccount account)
    {
        await using var context = db.CreateContext();
        return await context.CustomerAccounts.AnyAsync(x => x.Id == account.Id);
    }

    private AppDbContext Runtime(params IInterceptor[] interceptors) =>
        PostgresFixture.CreateContext(db.RuntimeConnectionString, interceptors);

    private static CreateScopeCommandHandler CreateScope(AppDbContext context) => new(
        new CreateScopeCommandValidator(),
        new EfRepository<Scope, long>(context),
        new EfRepository<Person, long>(context),
        new EfRepository<Scope, long>(context),
        new EfRepository<CustomerAccount, long>(context),
        TestCustomerLimits.For(context),
        new WriteTransactions(context),
        new InvariantLocks(context));

    private static DeletePersonCommandHandler DeletePerson(AppDbContext context)
    {
        var persons = new EfRepository<Person, long>(context);

        return new DeletePersonCommandHandler(persons, new ScopeOwnershipChecker(persons), new AtomicWrites(context),
            new WriteTransactions(context), new InvariantLocks(context), TestCustomerScopeCascade.For(context),
            TestServerErrors.OutsideARequest);
    }

    private static HardDeletePersonCommandHandler HardDeletePerson(AppDbContext context) => new(
        new EfRepository<Person, long>(context),
        new EfRepository<Person, long>(context),
        new EfRepository<Application, long>(context),
        new EfRepository<Application, long>(context),
        new EfRepository<PasswordResetToken, long>(context),
        new EfRepository<PasswordResetToken, long>(context),
        new EfRepository<EmailVerificationToken, long>(context),
        new EfRepository<EmailVerificationToken, long>(context),
        new ErasedSubjects(context),
        new ScopeCascades(context),
        new WriteTransactions(context),
        new InvariantLocks(context),
        TestCustomerScopeCascade.For(context),
        TestServerErrors.OutsideARequest);
}
