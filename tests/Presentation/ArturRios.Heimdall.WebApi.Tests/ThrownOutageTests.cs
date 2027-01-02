using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Data.Configuration;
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
///     A temporary database failure that reaches the pipeline as an exception is answered as a save that fails
///     for one already is, whichever statement met it (#422, NFR-33): <c>503</c> with the data store's
///     "temporarily unavailable" message, through HTTP, against the real database and as the runtime login,
///     logged once at Warning. A read, the read that checks the caller's identity before the action, a lock
///     statement and a statement that writes several rows are each failed; any other failure stays the
///     unhandled error it was.
/// </summary>
/// <remarks>
///     <para>
///         The failure is made in three ways. <see cref="FailingCommand" /> raises a fault the provider reports as
///         transient in place of one statement. Once it is the real one of a database that restarts: the request
///         is held between two statements (<see cref="PauseAfter" />, the machinery of
///         <see cref="LockOrderTests" />), the test ends its server process, and the request goes on to a
///         statement the provider cannot send. And once it is the real one of a lock that is not given in time:
///         another session holds the row (<see cref="OtherWriter" />), and the request's lock statement waits past
///         its command timeout.
///     </para>
///     <para>
///         The deadlock's victim and the failed commit, which were answered this way before, keep their own
///         classes (<see cref="DeadlockVictimTests" />, <see cref="FailedCommitTests" />), and the two-factor
///         resend, which answers every failure alike, its own (<see cref="UniformResendAnswerTests" />).
///     </para>
/// </remarks>
[Collection(nameof(FunctionalCollection))]
public class ThrownOutageTests(PostgresFixture db)
{
    private const string ScopeLock = "SELECT 1 FROM heimdall.scope";

    /// <summary>PostgreSQL's SQLSTATE for <c>admin_shutdown</c>: what a session ended by the server is told.</summary>
    private const string AdminShutdown = "57P01";

    [FunctionalFact]
    public async Task GivenAReadFailsForATemporaryReason_WhenAnswered_ThenItIs503AndARetryGoesThrough()
    {
        // Given a scope, and the read of its permissions failing as a lost connection does
        var scope = await Seeds.ScopeAsync(db);
        var route = $"/api/scopes/{scope.PublicId}/permissions";
        var fault = new FailingCommand("SELECT", "scope_permission", transient: true);
        using var api = StartApi(fault);

        // When the permissions are listed (a query: it writes nothing)
        using var failed = await api.Host.Client.GetAsync(route);

        // Then the request is told to retry
        Assert.True(fault.Fired);
        await AssertTemporarilyUnavailableAsync(failed);
        Assert.IsType<InjectedDatabaseFault>(api.AssertLoggedOnceAsTemporary().GetBaseException());

        // And sent again, it goes through
        using var retry = await api.Host.Client.GetAsync(route);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenTheReadOfTheCallersIdentityFailsForATemporaryReason_WhenAnswered_ThenItIs503AndARetryGoesThrough()
    {
        // Given the read every authenticated request starts with, which checks that the token's person is still
        // there (ActorLivenessFilter), failing as a lost connection does
        var scope = await Seeds.ScopeAsync(db);
        var route = $"/api/scopes/{scope.PublicId}/permissions";
        var fault = new FailingCommand("SELECT", "person", transient: true, containing: "AS \"SecurityStamp\"");
        using var api = StartApi(fault);
        Assert.False(fault.Fired, "The fault was raised while the host started, not by the request.");

        // When any authenticated request is sent
        using var failed = await api.Host.Client.GetAsync(route);

        // Then it is told to retry, before its action runs, and not that its token is refused
        Assert.True(fault.Fired);
        await AssertTemporarilyUnavailableAsync(failed);
        Assert.IsType<InjectedDatabaseFault>(api.AssertLoggedOnceAsTemporary().GetBaseException());

        // And sent again, it goes through
        using var retry = await api.Host.Client.GetAsync(route);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenALockStatementFailsForATemporaryReason_WhenAnswered_ThenItIs503NothingIsKeptAndARetryGoesThrough()
    {
        // Given a scope with a member, and the statement that locks the scope's row failing (IInvariantLocks)
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        var route = $"/api/scopes/{scope.PublicId}/hard";
        var fault = new FailingCommand("SELECT", "scope", transient: true, containing: "KEY UPDATE");
        using var api = StartApi(fault);

        // When the scope is hard deleted (UC-05)
        using var failed = await api.Host.Client.DeleteAsync(route);

        // Then the request is told to retry, and nothing is deleted
        Assert.True(fault.Fired);
        await AssertTemporarilyUnavailableAsync(failed);
        await AssertNothingDeletedAsync(scope, member);
        Assert.IsType<InjectedDatabaseFault>(api.AssertLoggedOnceAsTemporary().GetBaseException());

        // And sent again, it goes through
        await AssertRetryDeletesAsync(api, route, scope, member);
    }

    [FunctionalFact]
    public async Task GivenAStatementThatWritesSeveralRowsFailsForATemporaryReason_WhenAnswered_ThenItIs503NothingIsKeptAndARetryGoesThrough()
    {
        // Given a scope with a member, and the statement that deletes the scope's persons failing (IScopeCascades),
        // inside the transaction that has already locked the scope and deleted what hangs from its persons
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        var route = $"/api/scopes/{scope.PublicId}/hard";
        var fault = new FailingCommand("DELETE", "person", transient: true);
        using var api = StartApi(fault);

        // When the scope is hard deleted
        using var failed = await api.Host.Client.DeleteAsync(route);

        // Then the request is told to retry, and its transaction is rolled back
        Assert.True(fault.Fired);
        await AssertTemporarilyUnavailableAsync(failed);
        await AssertNothingDeletedAsync(scope, member);
        Assert.IsType<InjectedDatabaseFault>(api.AssertLoggedOnceAsTemporary().GetBaseException());

        // And sent again, it goes through
        await AssertRetryDeletesAsync(api, route, scope, member);
    }

    [FunctionalFact]
    public async Task GivenTheRetirementOfAPersonsOtherResetLinksFailsForATemporaryReason_WhenAnswered_ThenItIs503NothingIsKeptAndARetryRetiresThem()
    {
        // Given a member holding two live reset links, and the statement that retires the one not followed
        // failing: the second write of the table, after the one that spends the link presented, in the
        // transaction that has by then written the password (#427)
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = await Seeds.ScopeAsync(db) });
        var token = await SeedResetTokenAsync(member);
        var other = await SeedResetTokenAsync(member);
        var request = new { token, newPassword = "N3w-Passw0rd!" };
        var fault = new FailingCommand("UPDATE", "password_reset_token", occurrence: 2, transient: true);
        using var api = StartApi(fault);

        // When the link is followed (UC-13)
        using var failed = await api.Host.Client.PostAsJsonAsync("/api/auth/password-reset", request);

        // Then the request is told to retry, and nothing of the reset is kept: both links are live, and the
        // password is the old one
        Assert.True(fault.Fired);
        await AssertTemporarilyUnavailableAsync(failed);
        Assert.Equal(new[] { false, false }, await UsedAsync(token, other));
        Assert.Equal(member.PasswordHash, await PasswordHashAsync(member));
        Assert.IsType<InjectedDatabaseFault>(api.AssertLoggedOnceAsTemporary().GetBaseException());

        // And sent again, it goes through, and the other link is retired with it
        using var retry = await api.Host.Client.PostAsJsonAsync("/api/auth/password-reset", request);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(new[] { true, true }, await UsedAsync(token, other));
        Assert.NotEqual(member.PasswordHash, await PasswordHashAsync(member));
    }

    [FunctionalFact]
    public async Task GivenARequestsServerProcessIsEndedBetweenTwoStatements_WhenAnswered_ThenItIs503NothingIsKeptAndARetryGoesThrough()
    {
        // Given a scope's hard delete held once it has locked the scope, its first statement
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        var route = $"/api/scopes/{scope.PublicId}/hard";
        var hold = new PauseAfter(ScopeLock);
        using var api = StartApi(hold);
        var deletion = api.Host.Client.DeleteAsync(route);
        await Task.WhenAny(hold.Reached, deletion).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(hold.Reached.IsCompleted, "The request ended before it reached the statement it is held after.");

        // When its server process is ended, as a database that restarts ends it, and the request goes on to its
        // next statement
        await EndServerProcessAsync(hold.Pid);
        hold.Resume();
        using var failed = await deletion;

        // Then the request is told to retry, by the provider's own account of the failure, and nothing is kept
        await AssertTemporarilyUnavailableAsync(failed);
        await AssertNothingDeletedAsync(scope, member);
        var cause = api.AssertLoggedOnceAsTemporary();
        var ended = Assert.IsType<PostgresException>(cause.GetBaseException());
        Assert.Equal(AdminShutdown, ended.SqlState);
        Assert.True(ended.IsTransient);
        Assert.DoesNotContain(member.Email, cause.ToString());

        // And sent again, on a new connection, it goes through
        await AssertRetryDeletesAsync(api, route, scope, member);
    }

    [FunctionalFact]
    public async Task GivenALockStatementWaitsPastItsCommandTimeout_WhenAnswered_ThenItIs503NothingIsKeptAndARetryGoesThrough()
    {
        // Given a scope whose row another session holds, and the request's lock statement given one second
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        var route = $"/api/scopes/{scope.PublicId}/hard";
        using var api = StartApi(new CommandTimeoutOf(seconds: 1, ScopeLock));
        await using var other = await OtherWriter.HoldingAsync(db, "scope", scope.Id);

        // When the scope's hard delete waits for the row longer than that
        using var failed = await api.Host.Client.DeleteAsync(route);

        // Then the request is told to retry: the provider's timeout, which it reports as transient
        await AssertTemporarilyUnavailableAsync(failed);
        await AssertNothingDeletedAsync(scope, member);
        var cause = api.AssertLoggedOnceAsTemporary();
        Assert.True(Chain(cause).OfType<NpgsqlException>().Any(exception => exception.IsTransient), cause.ToString());
        Assert.IsType<TimeoutException>(cause.GetBaseException());

        // And sent again once the row is free, it goes through
        await other.RollbackAsync();
        await AssertRetryDeletesAsync(api, route, scope, member);
    }

    [FunctionalFact]
    public async Task GivenAReadFailsForAnotherReason_WhenAnswered_ThenItStays500()
    {
        // Given the read of a scope's permissions failing with a fault the provider does not call transient
        var scope = await Seeds.ScopeAsync(db);
        var fault = new FailingCommand("SELECT", "scope_permission");
        using var api = StartApi(fault);

        // When the permissions are listed
        using var failed = await api.Host.Client.GetAsync($"/api/scopes/{scope.PublicId}/permissions");

        // Then it is the unhandled error it was, logged by the exception middleware alone
        Assert.True(fault.Fired);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.DoesNotContain(RelationalErrors.TransientMessage, await failed.Content.ReadAsStringAsync());
        Assert.Empty(api.Answered.Entries);
        Assert.Equal(LogLevel.Error, Assert.Single(api.Unhandled.Entries).Level);
        Assert.IsType<InjectedDatabaseFault>(Assert.Single(api.Unhandled.Exceptions).GetBaseException());
    }

    [FunctionalFact]
    public async Task GivenTheReadOfTheCallersIdentityFailsForAnotherReason_WhenAnswered_ThenItStays500()
    {
        // Given the read that checks the token's person failing with a fault the provider does not call transient
        var scope = await Seeds.ScopeAsync(db);
        var fault = new FailingCommand("SELECT", "person", containing: "AS \"SecurityStamp\"");
        using var api = StartApi(fault);
        Assert.False(fault.Fired, "The fault was raised while the host started, not by the request.");

        // When any authenticated request is sent
        using var failed = await api.Host.Client.GetAsync($"/api/scopes/{scope.PublicId}/permissions");

        // Then it is the unhandled error it was
        Assert.True(fault.Fired);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Empty(api.Answered.Entries);
        Assert.Equal(LogLevel.Error, Assert.Single(api.Unhandled.Entries).Level);
    }

    /// <summary>
    ///     Ends the server process <paramref name="pid" />, as the database ends every session when it restarts
    ///     (<c>57P01</c>), and waits until it is gone, so what the held request does next meets no session.
    /// </summary>
    private async Task EndServerProcessAsync(int pid)
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();

        await using (var end = new NpgsqlCommand("SELECT pg_terminate_backend(@pid)", connection))
        {
            end.Parameters.AddWithValue("pid", pid);
            Assert.True((bool)(await end.ExecuteScalarAsync())!, $"Process {pid} could not be ended.");
        }

        await Poll.UntilAsync(async () =>
        {
            await using var gone = new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE pid = @pid", connection);
            gone.Parameters.AddWithValue("pid", pid);

            return (long)(await gone.ExecuteScalarAsync())! == 0;
        }, $"Process {pid} was still there after it was ended.");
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

    private static IEnumerable<Exception> Chain(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            yield return current;
        }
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

    /// <summary>Whether each of the reset links is spent, in the order given.</summary>
    private async Task<bool[]> UsedAsync(params string[] tokens)
    {
        await using var context = db.CreateContext();
        var used = new List<bool>();

        foreach (var hash in tokens.Select(SingleUseTokenHash.Of))
        {
            used.Add(await context.PasswordResetTokens.Where(x => x.TokenHash == hash).Select(x => x.Used).SingleAsync());
        }

        return [.. used];
    }

    private async Task<byte[]> PasswordHashAsync(Person person)
    {
        await using var context = db.CreateContext();
        return await context.Persons.Where(x => x.Id == person.Id).Select(x => x.PasswordHash).SingleAsync();
    }

    private async Task AssertNothingDeletedAsync(Scope scope, Person member)
    {
        await using var context = db.CreateContext();

        Assert.True(await context.Scopes.AnyAsync(x => x.Id == scope.Id));
        Assert.True(await context.Persons.AnyAsync(x => x.Id == member.Id));
        Assert.False(await context.ErasedSubjects.AnyAsync(x => x.Id == member.PublicId));
    }

    private async Task AssertRetryDeletesAsync(Api api, string route, Scope scope, Person member)
    {
        using var retry = await api.Host.Client.DeleteAsync(route);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);

        await using var context = db.CreateContext();

        Assert.False(await context.Scopes.AnyAsync(x => x.Id == scope.Id));
        Assert.False(await context.Persons.AnyAsync(x => x.Id == member.Id));
    }

    /// <summary>
    ///     A host whose every request context carries <paramref name="interceptors" />, authorized as a System
    ///     Admin, with the two loggers that write a line for a 5xx recorded.
    /// </summary>
    private static Api StartApi(params IInterceptor[] interceptors)
    {
        var answered = new RecordingLogger<ServerErrorLoggingFilter>();
        var unhandled = new RecordingLogger<ExceptionMiddleware>();
        var host = WebApiHost<Program>.Start(new WebApiHostOptions
        {
            EnvironmentName = "local",
            ConfigureServices = services =>
            {
                services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(interceptors));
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
        ///     rows (NFR-22), with the failure beside it, and none for an unhandled exception.
        /// </summary>
        /// <returns>The exception the line carries.</returns>
        public Exception AssertLoggedOnceAsTemporary()
        {
            var (level, message) = Assert.Single(Answered.Entries);
            Assert.Equal(LogLevel.Warning, level);
            Assert.Matches(@"^Request to api(/[a-z-]+|/\{\w+(:\w+)?\})+ answered 503 \(trace [0-9a-f]+\)$", message);
            Assert.Empty(Unhandled.Entries);

            var cause = Assert.Single(Answered.Exceptions);
            Assert.Contains(Chain(cause), exception => exception is DbException);

            return cause;
        }

        public void Dispose() => Host.Dispose();
    }

    /// <summary>
    ///     Gives the commands whose text starts with <paramref name="prefix" /> a command timeout of
    ///     <paramref name="seconds" />, so a lock one of them waits for is given up in a test's time and not the
    ///     provider's thirty seconds.
    /// </summary>
    private sealed class CommandTimeoutOf(int seconds, string prefix) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Shorten(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Shorten(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Shorten(command);
            return ValueTask.FromResult(result);
        }

        private void Shorten(DbCommand command)
        {
            if (command.CommandText.TrimStart().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                command.CommandTimeout = seconds;
            }
        }
    }
}
