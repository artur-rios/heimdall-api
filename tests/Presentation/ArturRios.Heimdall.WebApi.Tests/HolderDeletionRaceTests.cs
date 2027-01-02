using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Data.Persistence;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Security;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using ArturRios.Util.WebApi.Middleware;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     A holder's deletion (UC-09, UC-10) or erasure request (UC-42) beside a row of theirs committed after the
///     deletion took its locks (#402), through HTTP, against the real database and as the runtime login. The
///     deletion locks the scopes it read, then the accounts it read, and writes only those: a scope the holder
///     created meanwhile, or an account of theirs committed meanwhile, is not among them. The deletion refuses
///     itself whole, and the request is answered as a deadlock's victim is (NFR-33): <c>503</c> with the data
///     store's "temporarily unavailable" message, nothing kept, one Warning line, and the same request sent again
///     goes through. It was answered <c>500</c>. The line says that the deletion met a row committed after its
///     locks, and of which kind (#426): without that it is the line of a database that went away.
/// </summary>
/// <remarks>
///     The overlap is made, not hoped for, with the machinery of <see cref="LockOrderTests" />: one request is held
///     just after a statement (<see cref="PauseAfter" />), and the other is seen waiting on it in
///     <c>pg_stat_activity</c>, or finished, before the first goes on.
///     <para>
///         The anonymisation pass meets the same race and answers nobody: the person's transaction is rolled back,
///         the run logs the step and reports it, and the next run takes the person again. That is unchanged, and
///         pinned here. And a caller that took no locks at all is not a race: it is still an exception.
///     </para>
///     <para>
///         No request commits an account for a person beside their deletion any more: the opening of one (UC-80)
///         takes the lock the deletion holds and waits for it (#411, <see cref="AccountOpeningLockTests" />). The
///         cascade still refuses an account it did not lock, as it refuses a scope, so the test of that commits
///         the row itself, from another session.
///     </para>
/// </remarks>
[Collection(nameof(FunctionalCollection))]
public class HolderDeletionRaceTests(PostgresFixture db)
{
    private const string LogicalDeletion = "UC-09";
    private const string HardDeletion = "UC-10";
    private const string ErasureRequest = "UC-42";

    [FunctionalTheory]
    [InlineData(LogicalDeletion)]
    [InlineData(HardDeletion)]
    [InlineData(ErasureRequest)]
    public async Task GivenAScopeOfTheHoldersNotYetCommitted_WhenTheHolderIsDeleted_ThenItAnswers503AndARetryTakesTheNewScope(
        string useCase)
    {
        // Given a customer in force who alone owns a billed scope, and their creation of another (UC-01), held once
        // the scope is inserted and not yet committed
        var account = await CustomerSeeds.AccountAsync(db, Plan.GrowthId);
        var holder = await CustomerSeeds.HolderAsync(db, account);
        var owned = await CustomerSeeds.BilledScopeAsync(db, account);
        var hold = new PauseAfter("INSERT INTO heimdall.scope");
        using var api = StartApi(hold);
        var creation = SendAsync(
            api, HttpMethod.Post, "/api/scopes", AsHolder(holder), new { name = $"shop-{Guid.NewGuid():N}" });
        await ReachedAsync(hold, creation);

        // When the holder is deleted, which locks the scope they own, waits for the creation on the account's row,
        // and then finds a scope of theirs it did not lock
        var deletion = DeleteAsync(api, useCase, holder);
        await LockWaits.WaitForLockWaitersAsync(db, hold.Pid, 1, deletion);
        hold.Resume();
        using var created = await creation;
        using var refused = await deletion;

        // Then the scope was created, and the deletion is told to retry, with nothing of it kept
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        await AssertTemporarilyUnavailableAsync(refused);
        var untouched = (await PersonAsync(holder))!;
        Assert.False(untouched.IsDeleted);
        Assert.Null(untouched.ErasureRequestedAt);
        Assert.False(await TombstonedAsync(holder));
        Assert.Equal(2, (await LiveScopesAsync(account)).Count);
        var kept = (await AccountAsync(account))!;
        Assert.Equal(CustomerAccountStatuses.Active, kept.Status);
        Assert.Equal(Plan.GrowthId, kept.PlanId);
        Assert.Equal(holder.Id, kept.PersonId);
        api.AssertLoggedOnce(met: "a scope");

        // And sent again, it goes through, and takes the new scope with the holder
        using var retry = await DeleteAsync(api, useCase, holder);

        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Empty(await LiveScopesAsync(account));
        await AssertDeletedAsync(useCase, holder, account, scopesLeft: 2);
        Assert.Equal(useCase != HardDeletion, await ScopeExistsAsync(owned));
    }

    [FunctionalTheory]
    [InlineData(LogicalDeletion, "UPDATE heimdall.person", "deletion_kind")]
    [InlineData(HardDeletion, "SELECT 1 FROM heimdall.registration_invitation", null)]
    [InlineData(ErasureRequest, "UPDATE heimdall.person", "erasure_requested_at")]
    public async Task GivenAnAccountOfThePersonsCommittedAfterTheDeletionsGuard_WhenTheDeletionGoesOn_ThenItAnswers503AndARetryGoesThrough(
        string useCase, string heldAfter, string? containing)
    {
        // Given a Scope Admin who holds no account, and their deletion held after its guard has read that and
        // locked none (FR-BI-18)
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        var hold = new PauseAfter(heldAfter, containing);
        using var api = StartApi(hold);
        var deletion = DeleteAsync(api, useCase, person);
        await ReachedAsync(hold, deletion);

        // When an account of theirs is committed meanwhile, and the deletion goes on to the account it has now to
        // write. No request does that: the opening of an account (UC-80) waits for the deletion's locks (#411). The
        // test commits the row itself, from another session, as a writer that took none of those locks would
        var account = await CustomerSeeds.AccountAsync(db, holder: person);
        hold.Resume();
        using var refused = await deletion;

        // Then the deletion is told to retry, with nothing of it kept
        await AssertTemporarilyUnavailableAsync(refused);
        var untouched = (await PersonAsync(person))!;
        Assert.False(untouched.IsDeleted);
        Assert.Null(untouched.ErasureRequestedAt);
        Assert.False(await TombstonedAsync(person));
        var kept = (await AccountAsync(account))!;
        Assert.Equal(CustomerAccountStatuses.Active, kept.Status);
        Assert.Equal(person.Id, kept.PersonId);
        api.AssertLoggedOnce(met: "a customer account");

        // And sent again, it goes through, under the account's lock
        using var retry = await DeleteAsync(api, useCase, person);

        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        await AssertDeletedAsync(useCase, person, account, scopesLeft: 0);
    }

    // The scheduled pass is not a request: a race there ends that person's transaction, the run says so and logs
    // it, and the next run takes the person again, whichever way the cascade hands the race over.

    [FunctionalFact]
    public async Task GivenAScopeOfTheHoldersNotYetCommitted_WhenThePassRetriesTheirBlockedErasure_ThenTheyAreNotSuspendedUntilTheNextRun()
    {
        // Given a customer whose erasure was blocked when they asked and no longer is, and their creation of a
        // scope (UC-01), held once the scope is inserted and not yet committed
        var account = await CustomerSeeds.AccountAsync(db, Plan.GrowthId);
        var holder = await CustomerSeeds.HolderAsync(db, account);
        await using (var context = db.CreateContext())
        {
            await context.Persons.Where(x => x.Id == holder.Id).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.ErasureRequestedAt, s_longAgo)
                .SetProperty(x => x.ErasureBlockedReason, ErasureMessages.BlockedByLastScopeOwnership));
        }

        var hold = new PauseAfter("INSERT INTO heimdall.scope");
        using var api = StartApi(hold);
        var creation = SendAsync(
            api, HttpMethod.Post, "/api/scopes", AsHolder(holder), new { name = $"shop-{Guid.NewGuid():N}" });
        await ReachedAsync(hold, creation);
        var logs = new RecordingLogger<AnonymiseExpiredDeletionsCommandHandler>();

        // When the pass retries the request, waits for the creation on the account's row, and then finds a scope
        // of theirs it did not lock
        await using (var context = Runtime())
        {
            var run = IdentityAnonymisationTests.Handler(context, logger: logs)
                .HandleAsync(new AnonymiseExpiredDeletionsCommand());
            await LockWaits.WaitForLockWaitersAsync(db, hold.Pid, 1, run);
            hold.Resume();
            using var created = await creation;
            var result = await run;

            // Then the scope was created, and the run reports the retry that failed and logs it, by the person's
            // public id and with what it found
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            Assert.Contains(RetentionMessages.BlockedErasureRetryFailed, result.Errors);
            Assert.Single(logs.Entries,
                x => x.Level == LogLevel.Error && x.Message.Contains(holder.PublicId.ToString()));
            Assert.Contains(logs.Exceptions, x => x.Message.Contains("it didn't lock"));
        }

        // And the person is not suspended, with their new scope and their account as they were
        var blocked = (await PersonAsync(holder))!;
        Assert.False(blocked.IsDeleted);
        Assert.NotNull(blocked.ErasureBlockedReason);
        Assert.Single(await LiveScopesAsync(account));
        Assert.Equal(CustomerAccountStatuses.Active, (await AccountAsync(account))!.Status);

        // And the next run suspends them, and takes the new scope with them. (Dated from the request, the
        // suspension is past its window at once, so the same run goes on to erase them.)
        await using (var context = Runtime())
        {
            await IdentityAnonymisationTests.Handler(context).HandleAsync(new AnonymiseExpiredDeletionsCommand());
        }

        var suspended = (await PersonAsync(holder))!;
        Assert.True(suspended.IsDeleted);
        Assert.Null(suspended.ErasureBlockedReason);
        Assert.Empty(await LiveScopesAsync(account));
    }

    [FunctionalFact]
    public async Task GivenAScopeThePersonCameToOwnAfterThePassLockedTheirs_WhenThePassAnonymisesThem_ThenTheyAreLeftWholeForTheNextRun()
    {
        // Given a customer deleted long ago, past the window, and a billed scope of theirs committed once the pass
        // has locked the scopes it read and before it locks their account. No request does that to a person deleted
        // long ago, who can create nothing and be made an owner of nothing: the test commits the row itself, from
        // another session, where a live holder's own creation commits it (above)
        var account = await CustomerSeeds.AccountAsync(db, Plan.GrowthId);
        var holder = await CustomerSeeds.HolderAsync(db, account);
        var owned = await CustomerSeeds.BilledScopeAsync(db, account);
        await using (var context = db.CreateContext())
        {
            await context.Persons.Where(x => x.Id == holder.Id).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.IsDeleted, true)
                .SetProperty(x => x.DeletedAt, s_longAgo));
        }

        Scope? late = null;
        var logs = new RecordingLogger<AnonymiseExpiredDeletionsCommandHandler>();

        // When
        await using (var context = Runtime())
        {
            var locks = new CommittingBeforeAccountLocks(new InvariantLocks(context), account.Id,
                async () => late = await CustomerSeeds.BilledScopeAsync(db, account));
            var run = await IdentityAnonymisationTests.Handler(context, locks: locks, logger: logs)
                .HandleAsync(new AnonymiseExpiredDeletionsCommand());

            // Then the run reports that it was interrupted and logs it, with what it found, and does not name the
            // person as anonymised
            Assert.NotNull(late);
            Assert.Contains(RetentionMessages.AnonymisationInterrupted, run.Errors);
            Assert.DoesNotContain(holder.PublicId, run.Data!.AnonymisedIds);
            Assert.Contains(logs.Entries, x => x.Level == LogLevel.Error);
            Assert.Contains(logs.Exceptions, x => x.Message.Contains($"scopes [{late!.Id}]"));
        }

        // And nothing of the person's erasure was kept
        Assert.Null((await PersonAsync(holder))!.AnonymisedAt);
        Assert.True(await ScopeExistsAsync(owned));
        Assert.True(await ScopeExistsAsync(late!));
        Assert.Equal(holder.Id, (await AccountAsync(account))!.PersonId);

        // And the next run erases them, with both scopes and their account
        await using (var context = Runtime())
        {
            await IdentityAnonymisationTests.Handler(context).HandleAsync(new AnonymiseExpiredDeletionsCommand());
        }

        Assert.NotNull((await PersonAsync(holder))!.AnonymisedAt);
        Assert.False(await ScopeExistsAsync(owned));
        Assert.False(await ScopeExistsAsync(late!));
        Assert.Null(await AccountAsync(account));
    }

    // A caller that took no locks is a mistake in the code, which the same request sent again would meet again: it
    // is not answered as a race. It is still thrown, so a request is answered 500 and the mistake is seen.

    [FunctionalTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenATransactionThatTookNoLocks_WhenTheCascadeWrites_ThenItThrowsAndNothingIsWritten(bool permanent)
    {
        // Given a customer who alone owns a billed scope, and a transaction that locked nothing
        var account = await CustomerSeeds.AccountAsync(db, Plan.GrowthId);
        var holder = await CustomerSeeds.HolderAsync(db, account);
        var owned = await CustomerSeeds.BilledScopeAsync(db, account);
        await using var context = Runtime();
        var cascade = TestCustomerScopeCascade.For(context);

        // When
        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            var mistake = await Assert.ThrowsAsync<InvalidOperationException>(() => permanent
                ? cascade.FinishAsync(holder.Id, DateTime.UtcNow)
                : cascade.SuspendAsync(holder.Id, DateTime.UtcNow));

            // Then
            Assert.Contains("never took their locks", mistake.Message);
            await transaction.RollbackAsync();
        }

        Assert.Single(await LiveScopesAsync(account));
        Assert.True(await ScopeExistsAsync(owned));
        Assert.Equal(CustomerAccountStatuses.Active, (await AccountAsync(account))!.Status);
    }

    [FunctionalFact]
    public async Task GivenLocksTakenWithNothingToLock_WhenAsked_ThenTheTransactionTookThemAndTheNextStartsWithNone()
    {
        // Given
        var account = await CustomerSeeds.AccountAsync(db);
        await using var context = Runtime();
        var locks = new InvariantLocks(context);

        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            Assert.False(locks.TookScopeLocks);
            Assert.False(locks.TookCustomerAccountLocks);

            // When a holder's deletion that read no scope and no account takes its locks; the lock of one account
            // alone, as a scope's hard delete takes it, is not the deletion's guard
            await locks.LockAsync([], systemAdmins: true);
            await locks.LockCustomerAccountAsync(account.Id);
            var afterOneAccount = locks.TookCustomerAccountLocks;
            await locks.LockCustomerAccountsAsync([]);

            // Then what it finds unlocked afterwards was committed since
            Assert.True(locks.TookScopeLocks);
            Assert.False(afterOneAccount);
            Assert.True(locks.TookCustomerAccountLocks);
            Assert.True(locks.HoldsCustomerAccountLock(account.Id));
            await transaction.CommitAsync();
        }

        // And the context's next transaction has taken none
        await using (await context.Database.BeginTransactionAsync())
        {
            Assert.False(locks.TookScopeLocks);
            Assert.False(locks.TookCustomerAccountLocks);
            Assert.False(locks.HoldsCustomerAccountLock(account.Id));
        }
    }

    /// <summary>
    ///     Commits a row from another session once the transaction has read which accounts it will lock, the watched
    ///     one among them, and before it locks them: where a holder's own creation of a scope commits while their
    ///     deletion waits for it on the account's row.
    /// </summary>
    private sealed class CommittingBeforeAccountLocks(IInvariantLocks inner, long accountId, Func<Task> commit)
        : IInvariantLocks
    {
        private bool _committed;

        public Task LockAsync(IReadOnlyCollection<long> scopeIds, bool systemAdmins = false) =>
            inner.LockAsync(scopeIds, systemAdmins);

        public Task LockCustomerAccountAsync(long customerAccountId) => inner.LockCustomerAccountAsync(customerAccountId);

        public async Task LockCustomerAccountsAsync(IReadOnlyCollection<long> customerAccountIds)
        {
            if (!_committed && customerAccountIds.Contains(accountId))
            {
                _committed = true;
                await commit();
            }

            await inner.LockCustomerAccountsAsync(customerAccountIds);
        }

        public bool HoldsScopeLock(long scopeId) => inner.HoldsScopeLock(scopeId);

        public bool HoldsCustomerAccountLock(long customerAccountId) => inner.HoldsCustomerAccountLock(customerAccountId);

        public bool TookScopeLocks => inner.TookScopeLocks;

        public bool TookCustomerAccountLocks => inner.TookCustomerAccountLocks;
    }

    /// <summary>Older than any date another class seeds, so the pass takes this class's person first.</summary>
    private static readonly DateTime s_longAgo = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>A context of the test's own, as the runtime login.</summary>
    private AppDbContext Runtime() => PostgresFixture.CreateContext(db.RuntimeConnectionString);

    /// <summary>
    ///     What each deletion leaves of the holder and their account once it went through: a logical deletion and an
    ///     erasure request suspend them and take the account off its plan, a hard deletion removes both.
    /// </summary>
    private async Task AssertDeletedAsync(string useCase, Person holder, CustomerAccount account, int scopesLeft)
    {
        var deleted = await PersonAsync(holder);
        var left = await AccountAsync(account);

        if (useCase == HardDeletion)
        {
            Assert.Null(deleted);
            Assert.True(await TombstonedAsync(holder));
            Assert.Null(left);
            Assert.Equal(0, await ScopeCountAsync(account));

            return;
        }

        Assert.True(deleted!.IsDeleted);
        Assert.Equal(useCase == ErasureRequest, deleted.ErasureRequestedAt is not null);
        Assert.Equal(CustomerAccountStatuses.NoPlan, left!.Status);
        Assert.Null(left.PlanId);
        Assert.Equal(holder.Id, left.PersonId);
        Assert.Equal(scopesLeft, await ScopeCountAsync(account));
    }

    private static string AsSystemAdmin => TestTokens.ForRole((int)Roles.SystemAdmin);

    private static string AsHolder(Person holder) => TestTokens.For(holder.PublicId, (int)Roles.ScopeAdmin);

    /// <summary>The deletion of <paramref name="holder" /> as <paramref name="useCase" /> sends it.</summary>
    private static Task<HttpResponseMessage> DeleteAsync(Api api, string useCase, Person holder) => useCase switch
    {
        LogicalDeletion => SendAsync(api, HttpMethod.Delete, $"/api/persons/{holder.PublicId}", AsSystemAdmin),
        HardDeletion => SendAsync(api, HttpMethod.Delete, $"/api/persons/{holder.PublicId}/hard", AsSystemAdmin),
        ErasureRequest => SendAsync(
            api, HttpMethod.Post, "/api/auth/erasure-request", AsHolder(holder), new { password = Seeds.Password }),
        _ => throw new ArgumentOutOfRangeException(nameof(useCase), useCase, null)
    };

    private static async Task<HttpResponseMessage> SendAsync(
        Api api, HttpMethod method, string route, string token, object? body = null)
    {
        using var request = new HttpRequestMessage(method, route);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return await api.Host.Client.SendAsync(request);
    }

    private static async Task ReachedAsync(PauseAfter hold, Task request)
    {
        await Task.WhenAny(hold.Reached, request).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(hold.Reached.IsCompleted, "The request ended before it reached the statement it is held after.");
    }

    /// <summary>
    ///     The answer a deadlock's victim gets (NFR-33): 503, and the envelope a handler answers a repository's
    ///     transient failure with, a null <c>data</c> and the library's own message, with no <c>Retry-After</c>.
    /// </summary>
    private static async Task AssertTemporarilyUnavailableAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(HttpStatusCode.ServiceUnavailable == response.StatusCode, $"{(int)response.StatusCode}: {body}");
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.False(response.Headers.Contains("Retry-After"));

        var envelope = JsonDocument.Parse(body).RootElement;
        Assert.Equal(JsonValueKind.Null, envelope.GetProperty("data").ValueKind);
        Assert.Equal(
            [RelationalErrors.TransientMessage],
            envelope.GetProperty("errors").EnumerateArray().Select(error => error.GetString()));
        Assert.Empty(envelope.GetProperty("messages").EnumerateArray());
        Assert.False(envelope.GetProperty("success").GetBoolean());
    }

    private async Task<Person?> PersonAsync(Person person)
    {
        await using var context = db.CreateContext();
        return await context.Persons.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(x => x.Id == person.Id);
    }

    private async Task<CustomerAccount?> AccountAsync(CustomerAccount account)
    {
        await using var context = db.CreateContext();
        return await context.CustomerAccounts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == account.Id);
    }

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

    private async Task<bool> ScopeExistsAsync(Scope scope)
    {
        await using var context = db.CreateContext();
        return await context.Scopes.IgnoreQueryFilters().AnyAsync(x => x.Id == scope.Id);
    }

    private async Task<bool> TombstonedAsync(Person person)
    {
        await using var context = db.CreateContext();
        return await context.ErasedSubjects.AnyAsync(x => x.Id == person.PublicId);
    }

    /// <summary>
    ///     A host whose every request context carries <paramref name="hold" />, with the two loggers that write a
    ///     line for a 5xx recorded.
    /// </summary>
    private static Api StartApi(PauseAfter hold)
    {
        var answered = new RecordingLogger<ServerErrorLoggingFilter>();
        var unhandled = new RecordingLogger<ExceptionMiddleware>();
        var host = WebApiHost<Program>.Start(new WebApiHostOptions
        {
            EnvironmentName = "local",
            ConfigureServices = services =>
            {
                services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors((IInterceptor)hold));
                services.AddSingleton<ILogger<ServerErrorLoggingFilter>>(answered);
                services.AddSingleton<ILogger<ExceptionMiddleware>>(unhandled);
            }
        });

        return new Api(host, answered, unhandled);
    }

    private sealed record Api(
        WebApiHost<Program> Host,
        RecordingLogger<ServerErrorLoggingFilter> Answered,
        RecordingLogger<ExceptionMiddleware> Unhandled) : IDisposable
    {
        /// <summary>
        ///     One line for the 503, at Warning, naming the route by its template and saying why (#426): the deletion
        ///     met a row committed after its locks, and of which kind, so the line does not read as a database that
        ///     went away. Nothing of the caller or the rows, no id of either kind (NFR-22), no exception beside it,
        ///     and no line for an unhandled exception.
        /// </summary>
        public void AssertLoggedOnce(string met)
        {
            var (level, message) = Assert.Single(Answered.Entries);
            Assert.Equal(LogLevel.Warning, level);
            Assert.Matches(
                @"^Request to api/[a-z-]+(/\{\w+(:\w+)?\})?(/[a-z-]+)* answered 503 \(trace [0-9a-f]+\): " +
                $"the deletion met {met} of the person's committed after it took its locks$",
                message);
            Assert.DoesNotMatch(@"\d", message[message.IndexOf("): ", StringComparison.Ordinal)..]);
            Assert.Empty(Answered.Exceptions);
            Assert.Empty(Unhandled.Entries);
        }

        public void Dispose() => Host.Dispose();
    }
}
