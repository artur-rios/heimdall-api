using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Data.Persistence;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.WebApi.Security;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using ArturRios.Util.WebApi.Middleware;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     The request PostgreSQL ends to break a deadlock (<c>40P01</c>) is answered one way wherever the abort is
///     raised (#382): <c>503</c> with the data store's "temporarily unavailable" message, the answer a repository
///     write already gave, through HTTP, against the real database and as the runtime login. Nothing the request
///     wrote is kept, so the same request sent again goes through.
/// </summary>
/// <remarks>
///     <para>
///         The deadlocks are real and made, not hoped for, with the machinery of <see cref="LockOrderTests" />:
///         a request is held just after a statement (<see cref="PauseAfter" />), and the other side is seen waiting
///         on a lock in <c>pg_stat_activity</c> before the request goes on to the row that side holds.
///     </para>
///     <para>
///         <b>Which side PostgreSQL ends.</b> A session checks for a deadlock once, <c>deadlock_timeout</c> after
///         it starts to wait, and the one whose check finds the cycle is ended. So the side meant to survive is
///         made to wait first and its check kept from finding anything: the other writer of
///         <see cref="OtherWriter" /> waits with a <c>deadlock_timeout</c> no test reaches, and of two requests the
///         first to wait is given until its check has passed before the second closes the cycle.
///     </para>
///     <para>
///         The lock order of <c>IScopeCascades</c> (#260) leaves no two requests that take two existing rows in
///         opposite orders, so only one test here has a request on both sides: a reset link issued and followed
///         between two statements of a hard delete, which no row order covers. In the others the request waits
///         for a session of the test's own that took its rows the other way round.
///     </para>
/// </remarks>
[Collection(nameof(FunctionalCollection))]
public class DeadlockVictimTests(PostgresFixture db)
{
    private const string ScopeLock = "SELECT 1 FROM heimdall.scope";

    [FunctionalFact]
    public async Task GivenALinkIssuedDuringItsScopesHardDelete_WhenTheResetIsEndedInItsWriteOfThePerson_ThenItAnswers503()
    {
        // Given a scope's hard delete held once it has deleted its members' reset links, a link issued to a
        // member after that, and its reset held once it has spent the link
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        var deletionHold = new PauseAfter("DELETE FROM heimdall.password_reset_token");
        var resetHold = new PauseAfter("UPDATE heimdall.password_reset_token");
        using var api = StartApi(deletionHold, resetHold);

        var deletion = api.Host.Client.DeleteAsync($"/api/scopes/{scope.PublicId}/hard");
        await ReachedAsync(deletionHold, deletion);
        var token = await SeedResetTokenAsync(member);
        var reset = api.Host.Client.PostAsJsonAsync(
            "/api/auth/password-reset", new { token, newPassword = "N3w-Passw0rd!" });
        await ReachedAsync(resetHold, reset);

        // When the deletion goes on to the person, whose foreign key takes it to the link the reset holds, and
        // the reset then goes on to write the person the deletion holds
        deletionHold.Resume();
        Assert.True(await LockWaits.WaitUntilBlockedOrDoneAsync(db, deletionHold.Pid, deletion));
        await DeadlockCheckPassedAsync(deletionHold.Pid);
        resetHold.Resume();
        using var ended = await reset;
        using var kept = await deletion;

        // Then the reset is the one ended, and is told to retry; the deletion went through
        await AssertTemporarilyUnavailableAsync(ended);
        Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
        Assert.False(await ScopeExistsAsync(scope));
        Assert.False(await PersonExistsAsync(member));
        api.AssertLoggedOnce();
    }

    [FunctionalFact]
    public async Task GivenAScopesHardDeleteHoldingTheScope_WhenItIsEndedLockingTheScopesAccount_ThenItAnswers503AndARetryGoesThrough()
    {
        // Given a billed scope whose account another writer holds, and the scope's hard delete held once it has
        // locked the scope
        var account = await CustomerSeeds.AccountAsync(db);
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        var hold = new PauseAfter(ScopeLock);
        using var api = StartApi(hold);
        await using var other = await OtherWriter.HoldingAsync(db, "customer_account", account.Id);

        // When the other writer asks for the scope, and the deletion goes on to lock the account (IInvariantLocks)
        using var ended = await EndedByAsync(
            other, hold, api.Host.Client.DeleteAsync($"/api/scopes/{scope.PublicId}/hard"),
            "SELECT 1 FROM heimdall.scope WHERE id = @id FOR UPDATE", scope.Id);

        // Then the deletion is told to retry and nothing of it is kept; sent again, it goes through
        await AssertTemporarilyUnavailableAsync(ended);
        await AssertNothingDeletedAsync(scope, member);
        api.AssertLoggedOnce();
        await AssertRetryDeletesAsync(api, $"/api/scopes/{scope.PublicId}/hard", scope, member);
    }

    [FunctionalFact]
    public async Task GivenAScopesHardDeleteHoldingTheScope_WhenItIsEndedDeletingItsMembers_ThenItAnswers503AndARetryGoesThrough()
    {
        // Given a scope with a member whose row another writer holds, and the scope's hard delete held once it has
        // locked the scope
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        var hold = new PauseAfter(ScopeLock);
        using var api = StartApi(hold);
        await using var other = await OtherWriter.HoldingAsync(db, "person", member.Id);

        // When the other writer asks for the scope, and the deletion goes on to the statement that deletes the
        // scope's persons (IScopeCascades)
        using var ended = await EndedByAsync(
            other, hold, api.Host.Client.DeleteAsync($"/api/scopes/{scope.PublicId}/hard"),
            "SELECT 1 FROM heimdall.scope WHERE id = @id FOR UPDATE", scope.Id);

        // Then
        await AssertTemporarilyUnavailableAsync(ended);
        await AssertNothingDeletedAsync(scope, member);
        api.AssertLoggedOnce();
        await AssertRetryDeletesAsync(api, $"/api/scopes/{scope.PublicId}/hard", scope, member);
    }

    [FunctionalFact]
    public async Task GivenAScopesHardDeleteHoldingTheScope_WhenItIsEndedLockingItsMembersLinks_ThenItAnswers503AndARetryGoesThrough()
    {
        // Given a scope with a member whose reset link another writer holds, and the scope's hard delete held once
        // it has locked the scope
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        await SeedResetTokenAsync(member);
        var hold = new PauseAfter(ScopeLock);
        using var api = StartApi(hold);
        await using var other = await OtherWriter.HoldingAsync(db, "password_reset_token", member.Id, "person_id");

        // When the other writer asks for the scope, and the deletion goes on to lock its members' links by id
        // (SELECT … FOR UPDATE, #383)
        using var ended = await EndedByAsync(
            other, hold, api.Host.Client.DeleteAsync($"/api/scopes/{scope.PublicId}/hard"),
            "SELECT 1 FROM heimdall.scope WHERE id = @id FOR UPDATE", scope.Id);

        // Then
        await AssertTemporarilyUnavailableAsync(ended);
        await AssertNothingDeletedAsync(scope, member);
        api.AssertLoggedOnce();
        await AssertRetryDeletesAsync(api, $"/api/scopes/{scope.PublicId}/hard", scope, member);
    }

    [FunctionalFact]
    public async Task GivenAPersonsHardDeleteHoldingTheSystemAdminSet_WhenItIsEndedInARepositoryWrite_ThenItAnswers503AndARetryGoesThrough()
    {
        // Given a member whose reset link another writer holds, and the member's hard delete held once it has
        // taken its locks, which for a User is the System Admin set
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        await SeedResetTokenAsync(member);
        var hold = new PauseAfter("SELECT pg_advisory_xact_lock");
        using var api = StartApi(hold);
        await using var other = await OtherWriter.HoldingAsync(db, "password_reset_token", member.Id, "person_id");

        // When the other writer asks for the System Admin set, and the deletion goes on to delete the link in a
        // repository save
        using var ended = await EndedByAsync(
            other, hold, api.Host.Client.DeleteAsync($"/api/persons/{member.PublicId}/hard"),
            "SELECT pg_advisory_xact_lock(@id)", InvariantLocks.SystemAdminSetKey);

        // Then the answer is the one every other deadlock's victim gets
        await AssertTemporarilyUnavailableAsync(ended);
        Assert.True(await PersonExistsAsync(member));
        Assert.False(await TombstonedAsync(member));
        api.AssertLoggedOnce(thrown: false);

        using var retry = await api.Host.Client.DeleteAsync($"/api/persons/{member.PublicId}/hard");
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.False(await PersonExistsAsync(member));
    }

    // The writes ICustomerScopeCascade makes for a deletion or a move are repository saves too, and one PostgreSQL
    // ends is answered as the handler's own are: the cascade hands the save's error back to the handler.

    [FunctionalFact]
    public async Task GivenAScopesHardDeleteHoldingTheScope_WhenItIsEndedDeletingTheAccountItLeavesEmpty_ThenItAnswers503AndARetryGoesThrough()
    {
        // Given a holderless account's last scope, a notice of the account that another writer holds, and the
        // scope's hard delete held once it has locked the scope
        var frozen = await FrozenScopeAsync();
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = frozen.Scope });
        var hold = new PauseAfter(ScopeLock);
        using var api = StartApi(hold);
        await using var other = await OtherWriter.HoldingAsync(
            db, "customer_notice", frozen.Account.Id, "customer_account_id");

        // When the other writer asks for the scope, and the deletion goes on to delete the account it has emptied,
        // in a repository save whose foreign key takes it to the notice
        using var ended = await EndedByAsync(
            other, hold, api.Host.Client.DeleteAsync($"/api/scopes/{frozen.Scope.PublicId}/hard"),
            "SELECT 1 FROM heimdall.scope WHERE id = @id FOR UPDATE", frozen.Scope.Id);

        // Then the deletion is told to retry and nothing of it is kept; sent again, it goes through
        await AssertTemporarilyUnavailableAsync(ended);
        await AssertNothingDeletedAsync(frozen.Scope, member);
        Assert.True(await AccountExistsAsync(frozen.Account));
        api.AssertLoggedOnce(thrown: false);
        await AssertRetryDeletesAsync(api, $"/api/scopes/{frozen.Scope.PublicId}/hard", frozen.Scope, member);
        Assert.False(await AccountExistsAsync(frozen.Account));
    }

    [FunctionalFact]
    public async Task GivenAScopesMoveHoldingTheScope_WhenItIsEndedDeletingTheAccountItLeavesEmpty_ThenItAnswers503AndARetryGoesThrough()
    {
        // Given a holderless account's last scope and the account of the scope's other owner, a notice of the
        // first account that another writer holds, and the scope's move held once it has locked the scope
        var frozen = await FrozenScopeAsync();
        var target = await CustomerSeeds.AccountAsync(db, holder: frozen.CoOwner);
        var route = $"/api/scopes/{frozen.Scope.PublicId}/customer-account";
        var hold = new PauseAfter(ScopeLock);
        using var api = StartApi(hold);
        await using var other = await OtherWriter.HoldingAsync(
            db, "customer_notice", frozen.Account.Id, "customer_account_id");

        // When the other writer asks for the scope, and the move goes on to delete the account the scope left
        using var ended = await EndedByAsync(
            other, hold, api.Host.Client.PutAsJsonAsync(route, new { accountId = target.PublicId }),
            "SELECT 1 FROM heimdall.scope WHERE id = @id FOR UPDATE", frozen.Scope.Id);

        // Then the move is told to retry, and the scope is billed where it was; sent again, it goes through
        await AssertTemporarilyUnavailableAsync(ended);
        Assert.Equal(frozen.Account.Id, await BilledToAsync(frozen.Scope));
        Assert.True(await AccountExistsAsync(frozen.Account));
        api.AssertLoggedOnce(thrown: false);

        using var retry = await api.Host.Client.PutAsJsonAsync(route, new { accountId = target.PublicId });
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(target.Id, await BilledToAsync(frozen.Scope));
        Assert.False(await AccountExistsAsync(frozen.Account));
    }

    [FunctionalFact]
    public async Task GivenAPersonsHardDeleteHoldingTheirScope_WhenItIsEndedDeletingTheScopeTheyAloneOwn_ThenItAnswers503AndARetryGoesThrough()
    {
        // Given a customer who alone owns a billed scope, their ownership row held by another writer, and the
        // customer's hard delete held once it has locked the scope
        var account = await CustomerSeeds.AccountAsync(db);
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        var holder = await CustomerSeeds.HolderAsync(db, account);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        var hold = new PauseAfter(ScopeLock);
        using var api = StartApi(hold);
        await using var other = await OtherWriter.HoldingAsync(db, "scope_owner", scope.Id, "scope_id");

        // When the other writer asks for the scope, and the deletion goes on to delete the scope with the customer,
        // in a repository save whose foreign key takes it to the ownership
        using var ended = await EndedByAsync(
            other, hold, api.Host.Client.DeleteAsync($"/api/persons/{holder.PublicId}/hard"),
            "SELECT 1 FROM heimdall.scope WHERE id = @id FOR UPDATE", scope.Id);

        // Then the deletion is told to retry and nothing of it is kept: the customer, their scope and its member
        await AssertTemporarilyUnavailableAsync(ended);
        Assert.True(await PersonExistsAsync(holder));
        Assert.False(await TombstonedAsync(holder));
        await AssertNothingDeletedAsync(scope, member);
        Assert.True(await AccountExistsAsync(account));
        api.AssertLoggedOnce(thrown: false);

        // And sent again, it goes through: the account goes with its last scope
        using var retry = await api.Host.Client.DeleteAsync($"/api/persons/{holder.PublicId}/hard");
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.False(await PersonExistsAsync(holder));
        Assert.False(await ScopeExistsAsync(scope));
        Assert.False(await PersonExistsAsync(member));
        Assert.False(await AccountExistsAsync(account));
    }

    /// <summary>
    ///     Makes <paramref name="request" /> a deadlock's victim: waits until <paramref name="hold" /> holds it, has
    ///     <paramref name="other" />, which holds a row the request has still to take, ask for what the request
    ///     holds, and once the database reports that session waiting lets the request go on. The request then
    ///     waits for the other writer, its deadlock check finds the cycle, and PostgreSQL ends it.
    /// </summary>
    private async Task<HttpResponseMessage> EndedByAsync(
        OtherWriter other, PauseAfter hold, Task<HttpResponseMessage> request, string ask, long id)
    {
        await ReachedAsync(hold, request);

        var asked = other.AskAsync(ask, id);
        Assert.True(await LockWaits.WaitUntilBlockedOrDoneAsync(db, other.Pid, asked));
        hold.Resume();

        var response = await request;

        // The other writer was given what it waited for when the request's transaction ended.
        await asked;
        await other.RollbackAsync();

        return response;
    }

    private static async Task ReachedAsync(PauseAfter hold, Task request)
    {
        await Task.WhenAny(hold.Reached, request).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(hold.Reached.IsCompleted, "The request ended before it reached the statement it is held after.");
    }

    /// <summary>
    ///     Waits until the server process <paramref name="pid" /> has waited on its lock for longer than
    ///     <c>deadlock_timeout</c>: its one deadlock check has then run and found nothing, so a cycle closed from
    ///     now on is found by the other side's check.
    /// </summary>
    private async Task DeadlockCheckPassedAsync(int pid)
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();

        await Poll.UntilAsync(async () =>
        {
            await using var command = new NpgsqlCommand(
                """
                SELECT coalesce(bool_or(
                    clock_timestamp() - waitstart > current_setting('deadlock_timeout')::interval + interval '250 ms'), FALSE)
                FROM pg_locks WHERE pid = @pid AND NOT granted
                """, connection);
            command.Parameters.AddWithValue("pid", pid);

            return (bool)(await command.ExecuteScalarAsync())!;
        }, $"Process {pid} never waited on a lock past deadlock_timeout.");
    }

    /// <summary>
    ///     The one answer: 503, and the envelope a handler answers a repository's transient failure with, a null
    ///     <c>data</c> and the library's own message, with no <c>Retry-After</c>.
    /// </summary>
    private static async Task AssertTemporarilyUnavailableAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(HttpStatusCode.ServiceUnavailable == response.StatusCode, $"{(int)response.StatusCode}: {body}");
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.False(response.Headers.Contains("Retry-After"));

        var envelope = JsonDocument.Parse(body).RootElement;
        Assert.Equal(
            ["data", "errors", "messages", "success", "timestamp"],
            envelope.EnumerateObject().Select(property => property.Name).Order());
        Assert.Equal(JsonValueKind.Null, envelope.GetProperty("data").ValueKind);
        Assert.Equal(
            [RelationalErrors.TransientMessage],
            envelope.GetProperty("errors").EnumerateArray().Select(error => error.GetString()));
        Assert.Empty(envelope.GetProperty("messages").EnumerateArray());
        Assert.False(envelope.GetProperty("success").GetBoolean());
    }

    private async Task AssertNothingDeletedAsync(Scope scope, Person member)
    {
        Assert.True(await ScopeExistsAsync(scope));
        Assert.True(await PersonExistsAsync(member));
        Assert.False(await TombstonedAsync(member));
    }

    private async Task AssertRetryDeletesAsync(Api api, string route, Scope scope, Person member)
    {
        using var retry = await api.Host.Client.DeleteAsync(route);

        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.False(await ScopeExistsAsync(scope));
        Assert.False(await PersonExistsAsync(member));
    }

    private async Task<bool> ScopeExistsAsync(Scope scope)
    {
        await using var context = db.CreateContext();
        return await context.Scopes.AnyAsync(x => x.Id == scope.Id);
    }

    private async Task<bool> PersonExistsAsync(Person person)
    {
        await using var context = db.CreateContext();
        return await context.Persons.AnyAsync(x => x.Id == person.Id);
    }

    private async Task<bool> TombstonedAsync(Person person)
    {
        await using var context = db.CreateContext();
        return await context.ErasedSubjects.AnyAsync(x => x.Id == person.PublicId);
    }

    /// <summary>
    ///     A holderless account without a plan, its one scope kept by another owner (frozen, UC-82), and a notice
    ///     once sent for the account, which the account's deletion removes through its foreign key.
    /// </summary>
    private async Task<(Scope Scope, CustomerAccount Account, Person CoOwner)> FrozenScopeAsync()
    {
        var account = await CustomerSeeds.AccountAsync(db, planId: null, status: CustomerAccountStatuses.NoPlan);
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        var coOwner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [scope] });

        await using var context = db.CreateContext();
        await context.Persons.Where(x => x.Id == account.PersonId).ExecuteDeleteAsync();
        context.CustomerNotices.Add(new CustomerNotice
        {
            CustomerAccountId = account.Id,
            Kind = CustomerNoticeKinds.Suspended,
            CycleKey = DateTime.UtcNow.AddDays(-100),
            SentAt = DateTime.UtcNow.AddDays(-100)
        });
        await context.SaveChangesAsync();

        return (scope, account, coOwner);
    }

    private async Task<bool> AccountExistsAsync(CustomerAccount account)
    {
        await using var context = db.CreateContext();
        return await context.CustomerAccounts.AnyAsync(x => x.Id == account.Id);
    }

    private async Task<long?> BilledToAsync(Scope scope)
    {
        await using var context = db.CreateContext();
        return await context.Scopes.Where(x => x.Id == scope.Id).Select(x => x.CustomerAccountId).SingleAsync();
    }

    private async Task<string> SeedResetTokenAsync(Person person)
    {
        var token = SingleUseToken.New();

        await using var context = db.CreateContext();
        context.PasswordResetTokens.Add(new PasswordResetToken
        {
            PersonId = person.Id,
            TokenHash = SingleUseTokenHash.Of(token),
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        });
        await context.SaveChangesAsync();

        return token;
    }

    /// <summary>
    ///     A host whose every request context carries <paramref name="holds" />, authorized as a System Admin, with
    ///     the two loggers that write a line for a 5xx recorded.
    /// </summary>
    private static Api StartApi(params PauseAfter[] holds)
    {
        var answered = new RecordingLogger<ServerErrorLoggingFilter>();
        var unhandled = new RecordingLogger<ExceptionMiddleware>();
        var host = WebApiHost<Program>.Start(new WebApiHostOptions
        {
            EnvironmentName = "local",
            ConfigureServices = services =>
            {
                services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(holds.Cast<IInterceptor>()));
                services.AddSingleton<ILogger<ServerErrorLoggingFilter>>(answered);
                services.AddSingleton<ILogger<ExceptionMiddleware>>(unhandled);
            }
        });
        host.Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        return new Api(host, answered, unhandled);
    }

    private sealed record Api(
        WebApiHost<Program> Host,
        RecordingLogger<ServerErrorLoggingFilter> Answered,
        RecordingLogger<ExceptionMiddleware> Unhandled) : IDisposable
    {
        /// <summary>
        ///     One line for the 503, at Warning, naming the route by its template and nothing of the caller or the
        ///     rows (NFR-22), and none for an unhandled exception.
        /// </summary>
        /// <param name="thrown">
        ///     Whether the abort reached the pipeline as an exception, which the line then carries, or as a
        ///     repository's error, whose exception EF Core has logged.
        /// </param>
        public void AssertLoggedOnce(bool thrown = true)
        {
            var (level, message) = Assert.Single(Answered.Entries);
            Assert.Equal(LogLevel.Warning, level);
            Assert.Matches(@"^Request to api/[a-z-]+(/\{\w+(:\w+)?\})?(/[a-z-]+)* answered 503 \(trace [0-9a-f]+\)$", message);
            Assert.Empty(Unhandled.Entries);

            if (thrown)
            {
                var cause = Assert.Single(Answered.Exceptions);
                var ended = Assert.IsType<PostgresException>(cause.GetBaseException());
                Assert.Equal(DeadlockVictimFilter.DeadlockDetected, ended.SqlState);

                // What PostgreSQL and the provider say of it: a relation and a tuple's position at most, and
                // no statement, parameter or address.
                Assert.DoesNotContain("@", cause.ToString());
                Assert.DoesNotContain("test.local", cause.ToString());
            }
            else
            {
                Assert.Empty(Answered.Exceptions);
            }
        }

        public void Dispose() => Host.Dispose();
    }

    /// <summary>
    ///     The other writer of a deadlock: a session of the test's own that holds a row, as a transaction that took
    ///     its rows in another order than <c>IScopeCascades</c>' would, and then asks for what a request holds.
    ///     Its own deadlock check never runs within a test, so it is the request PostgreSQL ends.
    /// </summary>
    private sealed class OtherWriter(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public int Pid => connection.ProcessID;

        /// <summary>
        ///     Opens the session and locks the rows of <c>heimdall.<paramref name="table" /></c> whose
        ///     <paramref name="column" /> is <paramref name="id" /> (<c>FOR UPDATE</c>).
        /// </summary>
        public static async Task<OtherWriter> HoldingAsync(PostgresFixture db, string table, long id, string column = "id")
        {
            var connection = new NpgsqlConnection(db.ConnectionString);
            await connection.OpenAsync();
            var writer = new OtherWriter(connection, await connection.BeginTransactionAsync());

            await writer.ExecuteAsync("SET LOCAL deadlock_timeout = '10min'");
            await writer.AskAsync($"SELECT 1 FROM heimdall.{table} WHERE {column} = @id FOR UPDATE", id);

            return writer;
        }

        /// <summary>Runs a lock statement with one parameter, <c>@id</c>; the task ends when the lock is granted.</summary>
        public Task AskAsync(string sql, long id) => ExecuteAsync(sql, new NpgsqlParameter("id", id));

        public Task RollbackAsync() => transaction.RollbackAsync();

        private async Task ExecuteAsync(string sql, params NpgsqlParameter[] parameters)
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddRange(parameters);
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
