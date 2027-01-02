using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Domain.Email;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Security;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Hashing;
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
///     The two-factor code resend (UC-46) answers a genuine challenge whose reissue throws exactly as it answers
///     a forged one (FR-2F-16, #412): the same <c>200</c>, the same body, through HTTP against the real database.
///     Nothing is mailed, and the failure is logged once, at Error, by the handler alone, with none of the
///     address, the code, the challenge or the person in the line or in the exception beside it (NFR-22). A
///     reissue the password-hash gate sheds (TH-03) is load, not a failure: it is answered the same and logged
///     once too, at Warning, with a text of its own and no exception (#419).
/// </summary>
/// <remarks>
///     <para>
///         <b>Why each of these.</b> A forged or expired challenge stops at its token and reaches none of the
///         statements below, so it was always answered <c>200</c>. A genuine one reached them, and each that
///         threw was answered by the pipeline instead: <c>500</c> for a read, the charge or a commit that
///         failed for good, <c>503</c> for the request PostgreSQL ends to break a deadlock (#382), for a commit
///         that fails for a temporary reason (#413) and for a saturated password-hash gate. Every test sends a
///         forged challenge first and compares the two answers whole.
///     </para>
///     <para>
///         <b>How they are failed.</b> A statement or a commit by the switches of <see cref="UnstoredLinkTests" />
///         and <see cref="FailedCommitTests" /> (<see cref="FailingCommand" />, <see cref="FailingCommit" />).
///         Twice the failure is the real one, with the machinery of <see cref="LockOrderTests" />: the request
///         is held after a statement (<see cref="PauseAfter" />), and then either its server process is ended,
///         as a database that restarts ends it, or sessions of the test's own (<see cref="OtherWriter" />) close
///         a ring around the lock it asks for, and PostgreSQL ends it (<c>40P01</c>).
///     </para>
///     <para>
///         <b>The ring.</b> The configuration's lock is the first statement of the reissue's transaction, so the
///         request holds no row when it asks, and no second session alone can deadlock with it. While it waits
///         it does hold its place in line for the row, which is enough for a ring of more: two sessions share
///         the row (<c>FOR SHARE</c>), so the request waits for them one after the other; a third queues for
///         the row behind the request, and the second sharer asks for a row the third holds. When the first
///         sharer lets go, the request starts to wait for the second, and that wait closes the ring. Every
///         step is watched in <c>pg_stat_activity</c>, none is timed, and only the request's deadlock check
///         runs within the test (<see cref="DeadlockVictimTests" />, "Which side PostgreSQL ends"). No request
///         of the API shares a configuration's row: the sessions are the test's, and what they show is what the
///         resend answers when PostgreSQL ends its lock statement, whatever ring did it.
///     </para>
///     <para>
///         <b>All of them at once</b> (#423). The OpenAPI document lists no <c>503</c> for the resend, on the
///         handler's word that nothing outside its catch reaches the database
///         (<see cref="ContainsItsFailuresAttribute" />). One test holds it to that: every statement either
///         request sends fails as a database that is down fails it (<see cref="Outage" />), the audit entry's
///         included, and a forged and a genuine challenge are still answered the one <c>200</c>.
///     </para>
///     <para>
///         <b>What is left.</b> The reissue is charged before the code goes out, so the charge stands wherever
///         the failure comes after it (FR-2F-13). The retirement of the code held and the new code are one
///         transaction (#403): up to its commit the code held stays the live one and still signs in; once the
///         new code is stored and something after it fails, the code held is retired and the new one was never
///         mailed, and the next code asked for signs in.
///     </para>
/// </remarks>
[Collection(nameof(FunctionalCollection))]
public class UniformResendAnswerTests(PostgresFixture db)
{
    private const string Configurations = "two_factor_auth";
    private const string Codes = "two_factor_email_code";
    private const string FirstCode = "135790";
    private const string NotAChallenge = "not-a-challenge-token";
    private const string ConfigurationLock = "SELECT 1 FROM heimdall.two_factor_auth";
    private static readonly TimeSpan s_bound = TimeSpan.FromSeconds(30);

    [FunctionalTheory]
    [InlineData("person", "public_id = @")]
    [InlineData(Configurations, "person_id = @")]
    public async Task GivenAReadOfTheReissueThrows_WhenAChallengeCodeIsAskedForAgain_ThenItIsAnsweredAsAForgedChallengeIsAndLoggedOnce(
        string table, string filter)
    {
        // Given a person at their second factor, and the read of their row, or of their configuration, failing:
        // the one that looks the row up by the id the challenge names, not the seeder's at start-up
        var person = await SeedPersonAtSecondFactorAsync("resend-read");
        var challengeToken = ChallengeOf(person);
        var fault = new FailingCommand("SELECT", table, containing: filter);
        using var api = StartApi(fault);
        using var forged = await ResendAsync(api, NotAChallenge);
        Assert.False(fault.Fired);

        // When (UC-46)
        using var failed = await ResendAsync(api, challengeToken);

        // Then
        Assert.True(fault.Fired);
        var cause = await AssertAnsweredAsForgedAndLoggedOnceAsync(api, person, challengeToken, forged, failed);
        Assert.IsType<InjectedDatabaseFault>(cause.GetBaseException());

        // And no reissue was charged, and the code held still signs in
        await AssertTheCodeHeldStillSignsInAsync(api, person, challengeToken, reissuesCharged: 0);
    }

    [FunctionalFact]
    public async Task GivenTheChargeOfTheReissueThrows_WhenAChallengeCodeIsAskedForAgain_ThenItIsAnsweredAsAForgedChallengeIsAndLoggedOnce()
    {
        // Given a person at their second factor, and the conditional write that charges the reissue failing
        var person = await SeedPersonAtSecondFactorAsync("resend-charge");
        var challengeToken = ChallengeOf(person);
        var fault = new FailingCommand("UPDATE", Configurations);
        using var api = StartApi(fault);
        using var forged = await ResendAsync(api, NotAChallenge);
        Assert.False(fault.Fired);

        // When (UC-46)
        using var failed = await ResendAsync(api, challengeToken);

        // Then
        Assert.True(fault.Fired);
        var cause = await AssertAnsweredAsForgedAndLoggedOnceAsync(api, person, challengeToken, forged, failed);
        Assert.IsType<InjectedDatabaseFault>(cause.GetBaseException());

        // And the charge that failed was not made, and the code held still signs in
        await AssertTheCodeHeldStillSignsInAsync(api, person, challengeToken, reissuesCharged: 0);
    }

    [FunctionalFact]
    public async Task GivenTheLockOfTheReissueIsEndedToBreakADeadlock_WhenAChallengeCodeIsAskedForAgain_ThenItIsAnsweredAsAForgedChallengeIsAndLoggedOnce()
    {
        // Given a person at their second factor, and their resend held once it has charged the reissue, which
        // is committed: it holds nothing
        var person = await SeedPersonAtSecondFactorAsync("resend-deadlock");
        var bystander = await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = "resend-bystander" });
        var configuration = await ConfigurationAsync(person);
        var challengeToken = ChallengeOf(person);
        var hold = new PauseAfter("UPDATE heimdall.two_factor_auth");
        using var api = StartApi(hold);
        using var forged = await ResendAsync(api, NotAChallenge);
        Assert.False(hold.Reached.IsCompleted);
        var resend = ResendAsync(api, challengeToken);
        await ReachedAsync(hold, resend);

        // And two sessions that share the configuration's row, and a third that holds a row of its own
        await using var first = await OtherWriter.HoldingAsync(db, Configurations, configuration.Id, strength: "FOR SHARE");
        await using var second = await OtherWriter.HoldingAsync(db, Configurations, configuration.Id, strength: "FOR SHARE");
        await using var third = await OtherWriter.HoldingAsync(db, "person", bystander.Id);

        // When the reissue asks for the configuration's lock (LockTwoFactorAuthAsync): it is first in line for
        // the row, and waits for one of the two that share it
        hold.Resume();
        var (waitedFor, other) = await WaitedForAsync(resend, first, second);

        // And the third asks for the row, behind the reissue, and the other sharer for the third's row
        using var giveUp = new CancellationTokenSource();
        var thirdAsked = third.AskAsync($"{ConfigurationLock} WHERE id = @id FOR UPDATE", configuration.Id, giveUp.Token);
        Assert.True(await LockWaits.WaitUntilBlockedOrDoneAsync(db, third.Pid, thirdAsked));
        var otherAsked = other.AskAsync("SELECT 1 FROM heimdall.person WHERE id = @id FOR UPDATE", bystander.Id);
        Assert.True(await LockWaits.WaitUntilBlockedOrDoneAsync(db, other.Pid, otherAsked));

        // And the one the reissue waited for lets go: the reissue now waits for the other sharer, which closes
        // the ring. Its check is the only one that runs within the test, so it is the one PostgreSQL ends
        await waitedFor.RollbackAsync();
        using var ended = await resend.WaitAsync(s_bound);

        // (The third is now first in line and waits for the other sharer, which waits for it: it gives up.)
        await giveUp.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => thirdAsked);
        await third.RollbackAsync();
        await otherAsked;
        await other.RollbackAsync();

        // Then
        var cause = await AssertAnsweredAsForgedAndLoggedOnceAsync(api, person, challengeToken, forged, ended);
        var deadlock = Assert.IsType<PostgresException>(cause.GetBaseException());
        Assert.Equal(TemporaryDatabaseFailureFilter.DeadlockDetected, deadlock.SqlState);

        // And the reissue stays charged, and the code held still signs in
        await AssertTheCodeHeldStillSignsInAsync(api, person, challengeToken, reissuesCharged: 1);
    }

    [FunctionalFact]
    public async Task GivenTheServerProcessOfTheReissueIsEndedInsideItsTransaction_WhenAChallengeCodeIsAskedForAgain_ThenItIsAnsweredAsAForgedChallengeIsAndLoggedOnce()
    {
        // Given a person at their second factor, and their resend held once it has locked their configuration
        var person = await SeedPersonAtSecondFactorAsync("resend-outage");
        var challengeToken = ChallengeOf(person);
        var hold = new PauseAfter(ConfigurationLock, "FOR NO KEY UPDATE");
        using var api = StartApi(hold);
        using var forged = await ResendAsync(api, NotAChallenge);
        Assert.False(hold.Reached.IsCompleted);
        var resend = ResendAsync(api, challengeToken);
        await ReachedAsync(hold, resend);

        // When its server process is ended, as a database that restarts ends it, and the reissue goes on to
        // read the codes it is to retire
        await EndServerProcessAsync(hold.Pid);
        hold.Resume();
        using var failed = await resend.WaitAsync(s_bound);

        // Then, by the provider's own account of the failure
        var cause = await AssertAnsweredAsForgedAndLoggedOnceAsync(api, person, challengeToken, forged, failed);
        Assert.True(Chain(cause).OfType<NpgsqlException>().Any(), cause.ToString());

        // And the reissue stays charged, and on a new connection the code held still signs in
        await AssertTheCodeHeldStillSignsInAsync(api, person, challengeToken, reissuesCharged: 1);
    }

    [FunctionalTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenTheCommitOfTheReissueFails_WhenAChallengeCodeIsAskedForAgain_ThenItIsAnsweredAsAForgedChallengeIsAndLoggedOnce(
        bool transient)
    {
        // Given a person at their second factor, and the commit that stores their new code failing, for a
        // temporary reason (a lost connection, which any other request is answered 503 for, #413) or for good
        var person = await SeedPersonAtSecondFactorAsync("resend-commit");
        var challengeToken = ChallengeOf(person);
        var fault = new FailingCommit("INSERT", Codes, transient: transient);
        using var api = StartApi(fault);
        using var forged = await ResendAsync(api, NotAChallenge);
        Assert.False(fault.Fired);

        // When (UC-46)
        using var failed = await ResendAsync(api, challengeToken);

        // Then
        Assert.True(fault.Fired);
        var cause = await AssertAnsweredAsForgedAndLoggedOnceAsync(api, person, challengeToken, forged, failed);
        Assert.IsType<InjectedDatabaseFault>(cause.GetBaseException());
        Assert.Equal(transient, Chain(cause).OfType<TransientCommitException>().Any());

        // And the reissue stays charged, and the code held, whose retirement was rolled back, still signs in
        await AssertTheCodeHeldStillSignsInAsync(api, person, challengeToken, reissuesCharged: 1);
    }

    [FunctionalTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenTheReissueFailsOnceItsCodeIsStored_WhenAChallengeCodeIsAskedForAgain_ThenItIsAnsweredAsAForgedChallengeIsAndTheNextCodeAskedForSignsIn(
        bool atTheCommit)
    {
        // Given a scope's member at their second factor, and either the commit of their new code applied by
        // the database and reported as lost, or the read of their scope's sender (FR-SR-17) failing after it
        var scope = await Seeds.ScopeAsync(db);
        var person = await SeedPersonAtSecondFactorAsync("resend-stored", scope);
        var challengeToken = ChallengeOf(person);
        var commit = new FailingCommit("INSERT", Codes, applied: true);
        var read = new FailingCommand("SELECT", "scope");
        using var api = atTheCommit ? StartApi(commit) : StartApi(read);
        using var forged = await ResendAsync(api, NotAChallenge);
        Assert.False(commit.Fired || read.Fired);

        // When (UC-46)
        using var failed = await ResendAsync(api, challengeToken);

        // Then
        Assert.True(atTheCommit ? commit.Fired : read.Fired);
        var cause = await AssertAnsweredAsForgedAndLoggedOnceAsync(api, person, challengeToken, forged, failed);
        Assert.IsType<InjectedDatabaseFault>(cause.GetBaseException());

        // And the reissue is charged, the code held is retired, and the code that replaced it was never mailed
        Assert.Equal(1, (await ConfigurationAsync(person)).EmailCodeReissueCount);
        var codes = await CodesAsync(person);
        Assert.Equal(2, codes.Count);
        Assert.True(codes[0].Used);
        Assert.False(codes[1].Used);
        using var old = await VerifyAsync(api, challengeToken, FirstCode);
        Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);

        // And the person asks again, as the answer lets them (UC-46): that code is mailed, and signs in
        using var retry = await ResendAsync(api, challengeToken);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        var mail = Assert.Single(api.Mailed(person.Email));
        Assert.Equal(2, (await ConfigurationAsync(person)).EmailCodeReissueCount);
        using var verification = await VerifyAsync(api, challengeToken, mail.Code);
        Assert.Equal(HttpStatusCode.OK, verification.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenTheDatabaseFailsEveryStatement_WhenAChallengeCodeIsAskedForAgain_ThenAForgedAndAGenuineChallengeAreAnsweredAsBeforeTheOutage()
    {
        // Given a person at their second factor, and what a forged challenge is answered while the database is up
        var person = await SeedPersonAtSecondFactorAsync("resend-down");
        var challengeToken = ChallengeOf(person);
        var outage = new Outage();
        using var api = StartApi(outage);
        using var before = await ResendAsync(api, NotAChallenge);
        Assert.Empty(outage.Failed);

        // When the database fails every statement it is sent, for a temporary reason, which the pipeline answers
        // 503 wherever one is thrown to it (NFR-33, #422), and a forged challenge and then a genuine one ask
        // (UC-46)
        outage.Begin();
        using var forged = await ResendAsync(api, NotAChallenge);
        var failedForTheForged = outage.Failed;
        using var genuine = await ResendAsync(api, challengeToken);
        var failedForTheGenuine = outage.Failed.Skip(failedForTheForged.Count).ToList();
        outage.End();

        // Then the forged one is answered as before the outage. The check of its token reads no database: the
        // one statement the request sends is its audit entry's, whose failure is the audit writer's to log
        Assert.StartsWith("200 ", await AnswerAsync(before));
        Assert.Equal(await AnswerAsync(before), await AnswerAsync(forged));
        Assert.StartsWith("INSERT INTO heimdall.audit_log", Assert.Single(failedForTheForged));

        // And so is the genuine one, whose reissue met the outage at its first read: no 503 from the handler, the
        // check of its token or anything around them, which is what lets the document list none (#423)
        var cause = await AssertAnsweredAsForgedAndLoggedOnceAsync(api, person, challengeToken, before, genuine);
        Assert.True(Assert.IsType<InjectedDatabaseFault>(cause.GetBaseException()).IsTransient);
        Assert.Collection(
            failedForTheGenuine,
            statement => Assert.Matches(@"^SELECT\b.*\bFROM heimdall\.person\b", statement),
            statement => Assert.StartsWith("INSERT INTO heimdall.audit_log", statement));

        // And once the database is back no reissue was charged, and the code held still signs in
        await AssertTheCodeHeldStillSignsInAsync(api, person, challengeToken, reissuesCharged: 0);
    }

    [FunctionalFact]
    public async Task GivenPasswordHashingIsSaturated_WhenAChallengeCodeIsAskedForAgain_ThenItIsAnsweredAsAForgedChallengeIsAndLoggedOnceAsAWarning()
    {
        // Given a person at their second factor, and the one permit of the password-hash gate taken (TH-03).
        // The gate is static and the host runs in this process; functional tests run one at a time, and the
        // original gate is restored either way (AuthControllerLoginTests).
        var person = await SeedPersonAtSecondFactorAsync("resend-saturated");
        var challengeToken = ChallengeOf(person);
        using var api = StartApi();
        using var forged = await ResendAsync(api, NotAChallenge);
        var (resendsBefore, shedBefore) = await AuditedResendsAsync();

        var release = new TaskCompletionSource();
        var holding = new TaskCompletionSource();
        var original = PasswordHashGate.Shared;
        var saturated = new PasswordHashGate(1, TimeSpan.FromMilliseconds(100));
        PasswordHashGate.Shared = saturated;
        var holder = saturated.RunAsync(async () =>
        {
            holding.SetResult();
            await release.Task;
        });

        HttpResponseMessage shed;

        try
        {
            await holding.Task;

            // When (UC-46): the new code cannot be hashed
            shed = await ResendAsync(api, challengeToken);
        }
        finally
        {
            release.SetResult();
            await holder;
            PasswordHashGate.Shared = original;
        }

        // Then the caller gets what a forged challenge got, and no mail
        using (shed)
        {
            await AssertAnsweredAsForgedAsync(api, person, forged, shed);
        }

        // And the operator one line, from the handler alone: a Warning with its own text, since a shed is the
        // gate doing its work and not a fault (#419), and no exception, so a gate that sheds under load puts
        // no stack traces in the log (PasswordHashSaturationFilter)
        var (level, message) = Assert.Single(api.Reissue.Entries);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Equal("A two-factor email code was not sent again: the password-hash gate shed its reissue", message);
        Assert.Empty(api.Reissue.Exceptions);
        AssertNothingPersonal(person, challengeToken, message);
        Assert.Empty(api.Unhandled.Entries);
        Assert.Empty(api.Answered.Entries);

        // And its audit entry is that of any resend: succeeded, with no reason. None carries the gate's
        // refusal, which is the reason CREDENTIAL_VERIFICATION_SHEDDING counts, so a shed resend is not
        // counted there (#412, kept by #419)
        Assert.Equal((resendsBefore + 1, shedBefore), await AuditedResendsAsync());

        // And the reissue stays charged, and the code held still signs in
        await AssertTheCodeHeldStillSignsInAsync(api, person, challengeToken, reissuesCharged: 1);
    }

    /// <summary>
    ///     What a caller and an operator get of a reissue that threw. The caller: the status, headers and body a
    ///     forged challenge got, and no mail. The operator: one line, at Error, from the handler alone, whose text
    ///     and whose exception name nothing of the person (NFR-22); nothing from the exception middleware, which
    ///     never saw the failure, nor from the filter that logs a 5xx, since there was none.
    /// </summary>
    /// <returns>The exception the line carries.</returns>
    private static async Task<Exception> AssertAnsweredAsForgedAndLoggedOnceAsync(
        Api api, Person person, string challengeToken, HttpResponseMessage forged, HttpResponseMessage failed)
    {
        await AssertAnsweredAsForgedAsync(api, person, forged, failed);

        var (level, message) = Assert.Single(api.Reissue.Entries);
        Assert.Equal(LogLevel.Error, level);
        Assert.Equal("A two-factor email code was not sent again: its reissue failed", message);
        var cause = Assert.Single(api.Reissue.Exceptions);
        AssertNothingPersonal(person, challengeToken, message, cause.ToString());

        Assert.Empty(api.Unhandled.Entries);
        Assert.Empty(api.Answered.Entries);

        return cause;
    }

    /// <summary>The caller's half: the status, headers and body a forged challenge got, and no mail.</summary>
    private static async Task AssertAnsweredAsForgedAsync(
        Api api, Person person, HttpResponseMessage forged, HttpResponseMessage answered)
    {
        var answer = await AnswerAsync(answered);

        Assert.StartsWith("200 ", await AnswerAsync(forged));
        Assert.Equal(await AnswerAsync(forged), answer);
        Assert.Contains(TwoFactorMessages.ChallengeCodeResent, answer);
        Assert.Empty(api.Mailed(person.Email));
    }

    /// <summary>None of <paramref name="texts" /> names the address, the code, the challenge or the person (NFR-22).</summary>
    private static void AssertNothingPersonal(Person person, string challengeToken, params string[] texts)
    {
        string[] personal =
        [
            "@", person.Email, FirstCode, challengeToken, TestTokens.SeededChallengeId.ToString("D"),
            TestTokens.SeededChallengeId.ToString("N"), person.PublicId.ToString("D"), person.PublicId.ToString("N")
        ];

        foreach (var text in texts)
        {
            Assert.DoesNotContain(personal, value => text.Contains(value, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    ///     The audit entries of resends that succeeded with no reason, and of resends the password-hash gate
    ///     refused. The endpoint is anonymous, so its entries name nobody and cannot be told apart by person:
    ///     the collection runs one test at a time, and a test counts what it adds (AuthControllerLoginTests).
    /// </summary>
    private async Task<(int Succeeded, int Shed)> AuditedResendsAsync()
    {
        await using var context = db.CreateContext();
        var resends = context.AuditLogs.AsNoTracking()
            .Where(entry => entry.Action == nameof(ResendTwoFactorChallengeCodeCommand));

        return (await resends.CountAsync(entry => entry.Succeeded && entry.FailureReason == null),
            await resends.CountAsync(entry => entry.FailureReason == AuthMessages.AuthenticationTemporarilyUnavailable));
    }

    /// <summary>
    ///     What a failure up to the commit leaves: the reissues charged so far, and the code the person holds as
    ///     the one live code, which completes the sign-in (UC-38).
    /// </summary>
    private async Task AssertTheCodeHeldStillSignsInAsync(Api api, Person person, string challengeToken, int reissuesCharged)
    {
        Assert.Equal(reissuesCharged, (await ConfigurationAsync(person)).EmailCodeReissueCount);
        Assert.False(Assert.Single(await CodesAsync(person)).Used);

        using var verification = await VerifyAsync(api, challengeToken, FirstCode);
        var body = await verification.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.OK == verification.StatusCode, $"{(int)verification.StatusCode}: {body}");
    }

    private static Task<HttpResponseMessage> ResendAsync(Api api, string challengeToken) =>
        api.Host.Client.PostAsJsonAsync("/api/auth/2fa/challenge/resend", new { challengeToken });

    private static Task<HttpResponseMessage> VerifyAsync(Api api, string challengeToken, string code) =>
        api.Host.Client.PostAsJsonAsync("/api/auth/2fa/verify", new { challengeToken, code });

    /// <summary>
    ///     Everything a caller can read of a response: its status, whether it says when to retry, its content
    ///     type and its body, with the time it was built blanked, which says nothing of what was asked.
    /// </summary>
    private static async Task<string> AnswerAsync(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.TryGetValues("Retry-After", out var values) ? string.Join(",", values) : "none";
        var body = Regex.Replace(
            await response.Content.ReadAsStringAsync(),
            "\"timestamp\":\"[^\"]*\"", "\"timestamp\":\"<when>\"", RegexOptions.IgnoreCase);

        return $"{(int)response.StatusCode} (Retry-After: {retryAfter}; {response.Content.Headers.ContentType}) {body}";
    }

    private static async Task ReachedAsync(PauseAfter hold, Task request)
    {
        await Task.WhenAny(hold.Reached, request).WaitAsync(s_bound);
        Assert.True(hold.Reached.IsCompleted, "The request ended before it reached the statement it is held after.");
    }

    private static IEnumerable<Exception> Chain(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            yield return current;
        }
    }

    /// <summary>Which of the two sharers the request waits for first (<see cref="LockWaits.WaitedForAsync" />).</summary>
    private Task<(OtherWriter WaitedFor, OtherWriter Other)> WaitedForAsync(
        Task request, OtherWriter first, OtherWriter second) =>
        LockWaits.WaitedForAsync(db, request, first, second);

    /// <summary>
    ///     Ends the server process <paramref name="pid" />, as the database ends every session when it restarts
    ///     (<c>57P01</c>), and waits until it is gone, so what the held request does next meets no session
    ///     (<see cref="FailedCommitTests" />).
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

    private static string ChallengeOf(Person person) => TestTokens.ForMfaPending(person.PublicId, (int)person.RoleId);

    /// <summary>
    ///     A person whose sign-in stopped at the second factor: an active configuration with the email method
    ///     and a challenge outstanding, as a sign-in leaves it, and the one live code it mailed,
    ///     <see cref="FirstCode" />, seeded since a mailed code's plaintext is never stored. A System Admin, or
    ///     a member of <paramref name="memberOf" />, whose codes are sent from their scope's sender.
    /// </summary>
    private async Task<Person> SeedPersonAtSecondFactorAsync(string emailPrefix, Scope? memberOf = null)
    {
        var person = await Seeds.PersonAsync(
            db, memberOf is null ? Roles.SystemAdmin : Roles.User,
            new PersonOptions { EmailPrefix = emailPrefix, MemberOf = memberOf });

        await using var context = db.CreateContext();

        var configuration = new TwoFactorAuth
        {
            PersonId = person.Id,
            IsActive = true,
            EmailEnabled = true,
            ChallengeId = TestTokens.SeededChallengeId
        };
        context.TwoFactorAuths.Add(configuration);
        await context.SaveChangesAsync();

        context.TwoFactorEmailCodes.Add(new TwoFactorEmailCode
        {
            TwoFactorAuthId = configuration.Id,
            CodeHash = Hash.EncodeWithRandomSalt(FirstCode, out var salt, PasswordHashing.Configuration),
            Salt = salt,
            ExpiresAt = DateTime.UtcNow.AddMinutes(10)
        });
        await context.SaveChangesAsync();

        return person;
    }

    private async Task<List<TwoFactorEmailCode>> CodesAsync(Person person)
    {
        await using var context = db.CreateContext();

        return await context.TwoFactorEmailCodes.AsNoTracking()
            .Where(code => code.TwoFactorAuth.PersonId == person.Id)
            .OrderBy(code => code.Id)
            .ToListAsync();
    }

    private async Task<TwoFactorAuth> ConfigurationAsync(Person person)
    {
        await using var context = db.CreateContext();
        return await context.TwoFactorAuths.AsNoTracking().SingleAsync(x => x.PersonId == person.Id);
    }

    private sealed record Mail(string Email, string Code);

    /// <summary>Stands where the code sender does, and keeps what it was asked to mail.</summary>
    private sealed class RecordingCodeSender : ITwoFactorEmailSender
    {
        public ConcurrentQueue<Mail> Sent { get; } = new();

        public Task SendAsync(string email, string code, EmailSender? sender)
        {
            Sent.Enqueue(new Mail(email, code));
            return Task.CompletedTask;
        }
    }

    /// <summary>
    ///     A database that fails every statement it is sent while the outage lasts, as one that is unreachable or
    ///     restarting does: each throws the fault a provider reports as transient, before it is sent.
    /// </summary>
    private sealed class Outage : DbCommandInterceptor
    {
        private readonly ConcurrentQueue<string> _failed = new();
        private volatile bool _on;

        /// <summary>The statements failed so far, each as one line, in the order they were sent.</summary>
        public IReadOnlyList<string> Failed => [.. _failed];

        public void Begin() => _on = true;

        public void End() => _on = false;

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result) => Fail(command, result);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Fail(command, result));

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result) => Fail(command, result);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Fail(command, result));

        public override InterceptionResult<object> ScalarExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result) => Fail(command, result);

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Fail(command, result));

        private T Fail<T>(DbCommand command, T result)
        {
            if (!_on)
            {
                return result;
            }

            _failed.Enqueue(Regex.Replace(command.CommandText.Trim(), @"\s+", " "));
            throw new InjectedDatabaseFault(transient: true);
        }
    }

    /// <summary>
    ///     A host whose every context carries <paramref name="interceptors" />, whose codes go to a recorder, and
    ///     whose three loggers that could write of the failure are recorded: the reissue's handler, the exception
    ///     middleware and the filter that logs a 5xx.
    /// </summary>
    private static Api StartApi(params IInterceptor[] interceptors)
    {
        var codes = new RecordingCodeSender();
        var reissue = new RecordingLogger<ResendTwoFactorChallengeCodeCommandHandler>();
        var answered = new RecordingLogger<ServerErrorLoggingFilter>();
        var unhandled = new RecordingLogger<ExceptionMiddleware>();
        var host = WebApiHost<Program>.Start(new WebApiHostOptions
        {
            EnvironmentName = "local",
            ConfigureServices = services =>
            {
                services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(interceptors));
                services.AddSingleton<ITwoFactorEmailSender>(codes);
                services.AddSingleton<ILogger<ResendTwoFactorChallengeCodeCommandHandler>>(reissue);
                services.AddSingleton<ILogger<ServerErrorLoggingFilter>>(answered);
                services.AddSingleton<ILogger<ExceptionMiddleware>>(unhandled);
            }
        });

        return new Api(host, codes, reissue, answered, unhandled);
    }

    private sealed record Api(
        WebApiHost<Program> Host,
        RecordingCodeSender Codes,
        RecordingLogger<ResendTwoFactorChallengeCodeCommandHandler> Reissue,
        RecordingLogger<ServerErrorLoggingFilter> Answered,
        RecordingLogger<ExceptionMiddleware> Unhandled) : IDisposable
    {
        public IReadOnlyList<Mail> Mailed(string email) =>
            [.. Codes.Sent.Where(mail => string.Equals(mail.Email, email, StringComparison.OrdinalIgnoreCase))];

        public void Dispose() => Host.Dispose();
    }
}
