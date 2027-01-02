using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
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
using Npgsql;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     A request whose commit fails for a temporary reason is answered as a save that fails for one already is
///     (#413, NFR-33): <c>503</c> with the data store's "temporarily unavailable" message, through HTTP, against
///     the real database and as the runtime login, logged once at Warning. Any other failure of a commit stays
///     the unhandled error it was.
/// </summary>
/// <remarks>
///     <para>
///         The commit is failed in two ways. <see cref="FailingCommit" /> raises a fault in place of the commit
///         of the one transaction that writes a table, or just after the database has applied it. And once the
///         failure is the real one: the request is held after its last statement (<see cref="PauseAfter" />, the
///         machinery of <see cref="LockOrderTests" />), the test ends its server process as a database that
///         restarts does, and the request goes on to a commit the provider cannot send.
///     </para>
///     <para>
///         A failed commit does not say whether the database applied it. Here the test knows, because it made
///         the failure: nothing is kept when the commit never arrived, and the same request sent again goes
///         through; when it did arrive, the request sent again gets the answer of a repeat.
///     </para>
/// </remarks>
[Collection(nameof(FunctionalCollection))]
public class FailedCommitTests(PostgresFixture db)
{
    private const string ResetRoute = "/api/auth/password-reset";
    private const string ResetTokens = "password_reset_token";
    private const string NewPassword = "N3w-Passw0rd!";

    [FunctionalFact]
    public async Task GivenTheCommitOfARequestsTransactionFailsForATemporaryReason_WhenAnswered_ThenItIs503NothingIsKeptAndARetryGoesThrough()
    {
        // Given a reset link, and the commit of the transaction that spends it failing as a lost connection does
        var person = await SeedMemberAsync();
        var token = await SeedResetTokenAsync(person);
        var fault = new FailingCommit("UPDATE", ResetTokens);
        using var api = StartApi(fault);

        // When the link is followed (UC-13)
        using var failed = await ResetAsync(api, token);

        // Then the request is told to retry, and neither the link nor the password changed
        Assert.True(fault.Fired);
        await AssertTemporarilyUnavailableAsync(failed);
        Assert.False(await SpentAsync(token));
        Assert.Equal(person.PasswordHash, await PasswordHashAsync(person));
        Assert.IsType<InjectedDatabaseFault>(api.AssertLoggedOnceAsTemporary().GetBaseException());

        // And sent again, it goes through
        using var retry = await ResetAsync(api, token);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.True(await SpentAsync(token));
        Assert.NotEqual(person.PasswordHash, await PasswordHashAsync(person));
    }

    [FunctionalFact]
    public async Task GivenARequestsServerProcessIsEndedBeforeItsCommit_WhenAnswered_ThenItIs503NothingIsKeptAndARetryGoesThrough()
    {
        // Given a reset held once it has written the password, its last statement before the commit
        var person = await SeedMemberAsync();
        var token = await SeedResetTokenAsync(person);
        var hold = new PauseAfter("UPDATE heimdall.person");
        using var api = StartApi(hold);
        var reset = ResetAsync(api, token);
        await Task.WhenAny(hold.Reached, reset).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(hold.Reached.IsCompleted, "The request ended before it reached the statement it is held after.");

        // When its server process is ended, as a database that restarts ends it, and the request goes on to commit
        await EndServerProcessAsync(hold.Pid);
        hold.Resume();
        using var failed = await reset;

        // Then the request is told to retry, by the provider's own account of the failure, and nothing is kept
        await AssertTemporarilyUnavailableAsync(failed);
        Assert.False(await SpentAsync(token));
        Assert.Equal(person.PasswordHash, await PasswordHashAsync(person));
        var cause = api.AssertLoggedOnceAsTemporary();
        Assert.True(Chain(cause).OfType<NpgsqlException>().Any(), cause.ToString());
        Assert.DoesNotContain(person.Email, cause.ToString());

        // And sent again, on a new connection, it goes through
        using var retry = await ResetAsync(api, token);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.True(await SpentAsync(token));
    }

    [FunctionalFact]
    public async Task GivenACommitTheDatabaseAppliedAndReportedAsFailed_WhenTheRequestIsSentAgain_ThenItGetsTheAnswerOfARepeat()
    {
        // Given a reset link, and the commit that spends it applied by the database and then reported as lost
        var person = await SeedMemberAsync();
        var token = await SeedResetTokenAsync(person);
        var fault = new FailingCommit("UPDATE", ResetTokens, applied: true);
        using var api = StartApi(fault);

        // When the link is followed
        using var failed = await ResetAsync(api, token);

        // Then the request is told to retry, though the link is spent and the password changed
        Assert.True(fault.Fired);
        await AssertTemporarilyUnavailableAsync(failed);
        Assert.True(await SpentAsync(token));
        Assert.NotEqual(person.PasswordHash, await PasswordHashAsync(person));
        api.AssertLoggedOnceAsTemporary();

        // And sent again, it is answered as any second use of the link is (AF-13b)
        using var retry = await ResetAsync(api, token);
        Assert.Equal(HttpStatusCode.BadRequest, retry.StatusCode);
        Assert.Contains(AuthMessages.TokenAlreadyUsed, await retry.Content.ReadAsStringAsync());
    }

    [FunctionalFact]
    public async Task GivenAResetWhoseCommitWasAppliedAndReportedAsFailed_WhenAnotherLinkOfThePersonIsFollowed_ThenItNoLongerResetsThePassword()
    {
        // Given a person holding two live reset links, and the commit of the reset the first one makes applied
        // by the database and then reported as lost
        var person = await SeedMemberAsync();
        var token = await SeedResetTokenAsync(person);
        var other = await SeedResetTokenAsync(person);
        var fault = new FailingCommit("UPDATE", ResetTokens, applied: true);
        using var api = StartApi(fault);

        // When the first link is followed, and followed again as the 503 asks
        using var failed = await ResetAsync(api, token);
        using var retry = await ResetAsync(api, token);

        // Then the reset happened, whatever the two answers said
        Assert.True(fault.Fired);
        await AssertTemporarilyUnavailableAsync(failed);
        Assert.Equal(HttpStatusCode.BadRequest, retry.StatusCode);
        var reset = await PasswordHashAsync(person);
        Assert.NotEqual(person.PasswordHash, reset);

        // And the other link was retired with it (#427): following it is answered as a spent link is (AF-13b),
        // and the password stays the one the reset set
        using var second = await ResetAsync(api, other);
        var answer = await second.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.BadRequest == second.StatusCode, $"The person's other link answered {(int)second.StatusCode}: {answer}");
        Assert.Contains(AuthMessages.TokenAlreadyUsed, answer);
        Assert.Equal(reset, await PasswordHashAsync(person));
    }

    [FunctionalFact]
    public async Task GivenTheCommitOfATransactionThePersistenceLayerOpensFailsForATemporaryReason_WhenAnswered_ThenItIs503NothingIsKeptAndARetryGoesThrough()
    {
        // Given an application, and the commit of the transaction that stores a credential of it failing
        // (ApplicationCredentialSlots, a transaction of the data project's own)
        var (scope, _, application) = await ApplicationSeeds.SeedOwnedApplicationAsync(db);
        var route = ApplicationSeeds.Route(scope.PublicId, application.PublicId);
        var fault = new FailingCommit("INSERT", "application_credential");
        using var api = StartApi(fault);

        // When a credential is issued (UC-53)
        using var failed = await api.Host.Client.PostAsJsonAsync(route, new { });

        // Then the request is told to retry, and no credential is stored
        Assert.True(fault.Fired);
        await AssertTemporarilyUnavailableAsync(failed);
        Assert.Empty(await ApplicationSeeds.CredentialsOfAsync(db, application));
        api.AssertLoggedOnceAsTemporary();

        // And sent again, it goes through
        using var retry = await api.Host.Client.PostAsJsonAsync(route, new { });
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.Single(await ApplicationSeeds.CredentialsOfAsync(db, application));
    }

    [FunctionalFact]
    public async Task GivenTheCommitOfARequestsTransactionFailsForAnotherReason_WhenAnswered_ThenItStays500AndNothingIsKept()
    {
        // Given a reset link, and the commit that spends it failing with a fault the provider does not call transient
        var person = await SeedMemberAsync();
        var token = await SeedResetTokenAsync(person);
        var fault = new FailingCommit("UPDATE", ResetTokens, transient: false);
        using var api = StartApi(fault);

        // When the link is followed
        using var failed = await ResetAsync(api, token);

        // Then it is the unhandled error it was, logged by the exception middleware alone, and nothing is kept
        Assert.True(fault.Fired);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.DoesNotContain(RelationalErrors.TransientMessage, await failed.Content.ReadAsStringAsync());
        Assert.False(await SpentAsync(token));
        Assert.Equal(person.PasswordHash, await PasswordHashAsync(person));
        Assert.Empty(api.Answered.Entries);
        Assert.Equal(LogLevel.Error, Assert.Single(api.Unhandled.Entries).Level);
        Assert.IsType<InjectedDatabaseFault>(Assert.Single(api.Unhandled.Exceptions).GetBaseException());
    }

    [FunctionalFact]
    public async Task GivenARequestEndedAtItsCommitToBreakADeadlock_WhenAnswered_ThenItIs503AsBefore()
    {
        // Given a reset link, and the commit that spends it ended as a deadlock's victim is (40P01)
        var person = await SeedMemberAsync();
        var token = await SeedResetTokenAsync(person);
        var fault = new FailingCommit("UPDATE", ResetTokens, sqlState: TemporaryDatabaseFailureFilter.DeadlockDetected);
        using var api = StartApi(fault);

        // When the link is followed
        using var failed = await ResetAsync(api, token);

        // Then the answer is the one every deadlock's victim gets (#382), and nothing is kept
        Assert.True(fault.Fired);
        await AssertTemporarilyUnavailableAsync(failed);
        Assert.False(await SpentAsync(token));
        var ended = Assert.IsType<InjectedDatabaseFault>(api.AssertLoggedOnceAsTemporary().GetBaseException());
        Assert.Equal(TemporaryDatabaseFailureFilter.DeadlockDetected, ended.SqlState);
    }

    private static Task<HttpResponseMessage> ResetAsync(Api api, string token) =>
        api.Host.Client.PostAsJsonAsync(ResetRoute, new { token, newPassword = NewPassword });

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

    private async Task<bool> SpentAsync(string token)
    {
        var hash = SingleUseTokenHash.Of(token);

        await using var context = db.CreateContext();
        return await context.PasswordResetTokens.Where(x => x.TokenHash == hash).Select(x => x.Used).SingleAsync();
    }

    private async Task<byte[]> PasswordHashAsync(Person person)
    {
        await using var context = db.CreateContext();
        return await context.Persons.Where(x => x.Id == person.Id).Select(x => x.PasswordHash).SingleAsync();
    }

    /// <summary>A scope's member: a person a reset link may be followed for (FR-PR-08).</summary>
    private async Task<Person> SeedMemberAsync() =>
        await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = await Seeds.ScopeAsync(db) });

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
}
