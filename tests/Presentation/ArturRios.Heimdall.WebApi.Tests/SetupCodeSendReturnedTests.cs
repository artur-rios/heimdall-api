using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Domain.Email;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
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
///     The send an email two-factor setup reserves (UC-36, FR-2F-19) is given back when the setup fails before
///     its code is handed to the sender (FR-PE-16, #414, #420), through HTTP against the real database: the
///     request answers its failure, nothing is mailed, the person's account-email budget is exactly what it was
///     before the request, and the same request sent again goes through at once. It used to stay charged, so the
///     retry was refused <c>429</c> until the cooldown ended, and the person held no code that worked meanwhile.
/// </summary>
/// <remarks>
///     <para>
///         <b>Where the line is.</b> Everything between the reservation and the hand-over of the new code to
///         the sender gives the send back, stored code or not: the pending configuration's creation, the
///         retirement of a code held, the new code's insert, the commit, the read of the scope's sender that
///         follows it (#420), and whatever is thrown there. Once the code is handed to the sender the send
///         stands, whatever follows: a sender that throws, the configuration's last save. A commit the
///         database applied and reported as lost cannot be told from one it never saw (#413), so its send is
///         given back too. That code, and the one a failed read of the sender leaves stored, was never mailed:
///         the retry replaces it.
///     </para>
///     <para>
///         <b>How they are failed.</b> A statement or a commit by the switches of
///         <see cref="UnstoredTwoFactorCodeTests" /> and <see cref="FailedCommitTests" />
///         (<see cref="FailingCommand" />, <see cref="FailingCommit" />). Once the failure is the real one, with
///         the machinery of <see cref="LockOrderTests" /> and the ring of <see cref="UniformResendAnswerTests" />:
///         the request is held after its reservation (<see cref="PauseAfter" />), sessions of the test's own
///         (<see cref="OtherWriter" />) close a ring around the configuration's lock it asks for next, and
///         PostgreSQL ends it (<c>40P01</c>).
///     </para>
///     <para>
///         Every person starts with a budget already used (two sends in a window that ends in ten hours, the
///         last two hours ago), so "given back" is shown against a row that has something to lose: the three
///         columns are compared whole with what they were.
///     </para>
/// </remarks>
[Collection(nameof(FunctionalCollection))]
public class SetupCodeSendReturnedTests(PostgresFixture db)
{
    private const string Configurations = "two_factor_auth";
    private const string Codes = "two_factor_email_code";
    private const string FirstCode = "135790";
    private const string Reservation = "account_email_last_sent_at";
    private const string NotGivenBack = "The send reserved for a two-factor setup code";
    private static readonly TimeSpan s_bound = TimeSpan.FromSeconds(30);

    // Up to the hand-over of the new code to the sender: the send is given back.

    [FunctionalTheory]
    [InlineData(false, "INSERT", Configurations)]
    [InlineData(false, "INSERT", Codes)]
    [InlineData(true, "UPDATE", Codes)]
    [InlineData(true, "INSERT", Codes)]
    public async Task GivenAWriteAfterTheReservationFails_WhenAnEmailSetupIsInitiated_ThenItAnswers503TheSendIsGivenBackAndTheRetryGoesThroughAtOnce(
        bool pending, string verb, string table)
    {
        // Given a person with a budget in use, at their first setup or with a pending one whose code they hold,
        // and one write after the reservation failing: the pending configuration's creation, the retirement of
        // the code held, or the new code's insert
        var person = await SeedPersonAsync("send-back-write");
        var before = await SeedBudgetInUseAsync(person);
        if (pending)
        {
            await SeedPendingSetupAsync(person);
        }

        var fault = new FailingCommand(verb, table, transient: true);
        using var api = StartApi(fault);
        api.Host.Authorize(TestTokens.For(person.PublicId, (int)Roles.SystemAdmin));

        // When (UC-36)
        using var failed = await EnableAsync(api);

        // Then it answers its failure, and nothing is mailed
        Assert.True(fault.Fired);
        await AssertTemporarilyUnavailableAsync(failed);
        Assert.Empty(api.Mailed(person.Email));
        Assert.Empty(api.Unhandled.Entries);

        // And the budget is what it was before the request, and a code held is still the live one
        Assert.Equal(before, await BudgetAsync(person));
        Assert.Empty(api.Setup.Entries);
        bool[] held = pending ? [false] : [];
        Assert.Equal(held, (await CodesAsync(person)).Select(code => code.Used));

        // And sent again at once, it goes through: one code is mailed, charged as the third of the window
        await AssertTheRetryGoesThroughAsync(api, person, before);
    }

    [FunctionalTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenTheCommitOfTheNewCodeFails_WhenAnEmailSetupIsInitiated_ThenItAnswersItsFailureTheSendIsGivenBackAndTheRetryGoesThroughAtOnce(
        bool transient)
    {
        // Given a person at their first setup, and the commit that stores their code failing: for a temporary
        // reason (a lost connection, answered 503, #413) or for good (500)
        var person = await SeedPersonAsync("send-back-commit");
        var before = await SeedBudgetInUseAsync(person);
        var fault = new FailingCommit("INSERT", Codes, transient: transient);
        using var api = StartApi(fault);
        api.Host.Authorize(TestTokens.For(person.PublicId, (int)Roles.SystemAdmin));

        // When (UC-36)
        using var failed = await EnableAsync(api);

        // Then
        Assert.True(fault.Fired);
        if (transient)
        {
            await AssertTemporarilyUnavailableAsync(failed);
        }
        else
        {
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        }

        Assert.Empty(api.Mailed(person.Email));
        Assert.Empty(await CodesAsync(person));

        // And the send is given back, and sent again at once the request goes through
        Assert.Equal(before, await BudgetAsync(person));
        Assert.Empty(api.Setup.Entries);
        await AssertTheRetryGoesThroughAsync(api, person, before);
    }

    [FunctionalFact]
    public async Task GivenTheCommitOfTheNewCodeIsAppliedAndReportedLost_WhenAPendingEmailSetupIsInitiatedAgain_ThenTheSendIsGivenBackAndOnlyTheRetrysCodeConfirms()
    {
        // Given a person with a pending setup whose code they hold, and the commit of its replacement applied
        // by the database and reported as lost: the request cannot tell it from a commit that never arrived
        var person = await SeedPersonAsync("send-back-applied");
        var before = await SeedBudgetInUseAsync(person);
        await SeedPendingSetupAsync(person);
        var fault = new FailingCommit("INSERT", Codes, applied: true);
        using var api = StartApi(fault);
        api.Host.Authorize(TestTokens.For(person.PublicId, (int)Roles.SystemAdmin));

        // When (UC-36, AF-36d)
        using var failed = await EnableAsync(api);

        // Then it is answered as any commit that fails for a temporary reason, and nothing is mailed
        Assert.True(fault.Fired);
        await AssertTemporarilyUnavailableAsync(failed);
        Assert.Empty(api.Mailed(person.Email));

        // And the code held is retired, and the one that replaced it was never mailed
        Assert.Equal([true, false], (await CodesAsync(person)).Select(code => code.Used));

        // And the send is given back, so the person, who holds no code that works, gets one at once
        Assert.Equal(before, await BudgetAsync(person));
        await AssertTheRetryGoesThroughAsync(api, person, before);
    }

    [FunctionalFact]
    public async Task GivenTheLockOfTheNewCodeIsEndedToBreakADeadlock_WhenAPendingEmailSetupIsInitiatedAgain_ThenItAnswers503TheSendIsGivenBackAndTheRetryGoesThroughAtOnce()
    {
        // Given a person with a pending setup, and their setup held once it has reserved the send, which is
        // committed: it holds nothing
        var person = await SeedPersonAsync("send-back-deadlock");
        var bystander = await SeedPersonAsync("send-back-bystander");
        var before = await SeedBudgetInUseAsync(person);
        var configuration = await SeedPendingSetupAsync(person);
        var hold = new PauseAfter("UPDATE heimdall.person", Reservation);
        using var api = StartApi(hold);
        api.Host.Authorize(TestTokens.For(person.PublicId, (int)Roles.SystemAdmin));
        var setup = EnableAsync(api);
        await ReachedAsync(hold, setup);
        Assert.Equal(before.Sent + 1, (await BudgetAsync(person)).Sent);

        // And two sessions that share the configuration's row, and a third that holds a row of its own
        await using var first = await OtherWriter.HoldingAsync(db, Configurations, configuration.Id, strength: "FOR SHARE");
        await using var second = await OtherWriter.HoldingAsync(db, Configurations, configuration.Id, strength: "FOR SHARE");
        await using var third = await OtherWriter.HoldingAsync(db, "person", bystander.Id);

        // When the issuer asks for the configuration's lock (LockTwoFactorAuthAsync): it is first in line for
        // the row, and waits for one of the two that share it
        hold.Resume();
        var (waitedFor, other) = await LockWaits.WaitedForAsync(db, setup, first, second);

        // And the third asks for the row, behind the setup, and the other sharer for the third's row
        using var giveUp = new CancellationTokenSource();
        var thirdAsked = third.AskAsync(
            $"SELECT 1 FROM heimdall.{Configurations} WHERE id = @id FOR UPDATE", configuration.Id, giveUp.Token);
        Assert.True(await LockWaits.WaitUntilBlockedOrDoneAsync(db, third.Pid, thirdAsked));
        var otherAsked = other.AskAsync("SELECT 1 FROM heimdall.person WHERE id = @id FOR UPDATE", bystander.Id);
        Assert.True(await LockWaits.WaitUntilBlockedOrDoneAsync(db, other.Pid, otherAsked));

        // And the one the setup waited for lets go: the setup now waits for the other sharer, which closes the
        // ring. Its check is the only one that runs within the test, so it is the one PostgreSQL ends
        await waitedFor.RollbackAsync();
        using var ended = await setup.WaitAsync(s_bound);

        // (The third is now first in line and waits for the other sharer, which waits for it: it gives up.)
        await giveUp.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => thirdAsked);
        await third.RollbackAsync();
        await otherAsked;
        await other.RollbackAsync();

        // Then it is answered as a deadlock's victim is (NFR-33), by the filter that answers one, and nothing
        // is mailed
        await AssertTemporarilyUnavailableAsync(ended);
        var deadlock = Assert.IsType<PostgresException>(Assert.Single(api.Answered.Exceptions).GetBaseException());
        Assert.Equal(TemporaryDatabaseFailureFilter.DeadlockDetected, deadlock.SqlState);
        Assert.Empty(api.Mailed(person.Email));

        // And the send is given back, the code held is still the live one, and the retry goes through at once
        Assert.Equal(before, await BudgetAsync(person));
        Assert.Empty(api.Setup.Entries);
        Assert.Equal([false], (await CodesAsync(person)).Select(code => code.Used));
        await AssertTheRetryGoesThroughAsync(api, person, before);
    }

    [FunctionalTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenTheReadOfTheScopesSenderFailsOnceTheCodeIsStored_WhenAMemberInitiatesAnEmailSetup_ThenTheSendIsGivenBackAndTheRetryReplacesTheUnmailedCode(
        bool pending)
    {
        // Given a scope's member with a budget in use, at their first setup or with a pending one whose code they
        // hold, and the read of their scope's sender (FR-SR-17), which follows the commit of the code, failing
        var scope = await Seeds.ScopeAsync(db);
        var person = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { EmailPrefix = "send-back-read", MemberOf = scope });
        var before = await SeedBudgetInUseAsync(person);
        if (pending)
        {
            await SeedPendingSetupAsync(person);
        }

        var fault = new FailingCommand("SELECT", "scope", containing: "email_sender_address");
        using var api = StartApi(fault);
        api.Host.Authorize(TestTokens.For(person.PublicId, (int)Roles.User, scope.PublicId));

        // When (UC-36)
        using var failed = await EnableAsync(api);

        // Then the request fails with its code stored and not mailed, and a code held retired
        Assert.True(fault.Fired);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Empty(api.Mailed(person.Email));
        bool[] stored = pending ? [true, false] : [false];
        Assert.Equal(stored, (await CodesAsync(person)).Select(code => code.Used));

        // And the send is given back: nothing was handed to the sender (FR-PE-16, #420)
        Assert.Equal(before, await BudgetAsync(person));
        Assert.Empty(api.Setup.Entries);

        // And sent again at once, the request is admitted and replaces the unmailed code: every earlier code is
        // retired, and the one live code is the one mailed
        var mail = await AssertTheRetryIsAdmittedAsync(api, person, before);
        Assert.Equal([.. stored.Select(_ => true), false], (await CodesAsync(person)).Select(code => code.Used));

        // And that code confirms the setup (UC-37)
        await AssertConfirmsAsync(api, person, mail.Code);
    }

    // Once the code is handed to the sender: the send stands.

    [FunctionalFact]
    public async Task GivenTheSenderThrows_WhenAnEmailSetupIsInitiated_ThenTheSendStaysChargedAndTheRetryIsRefused()
    {
        // Given a person at their first setup, and a sender that throws once it is handed the code
        var person = await SeedPersonAsync("send-kept-sender");
        var before = await SeedBudgetInUseAsync(person);
        using var api = StartApi();
        api.Codes.Throws = true;
        api.Host.Authorize(TestTokens.For(person.PublicId, (int)Roles.SystemAdmin));

        // When (UC-36)
        using var failed = await EnableAsync(api);

        // Then the request fails, and the code was handed over
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Single(api.Mailed(person.Email));

        // And the send stays charged, whatever the sender did with it: asked again, it is refused
        await AssertTheSendStaysChargedAsync(api, person, before);
    }

    [FunctionalFact]
    public async Task GivenTheConfigurationsLastSaveFails_WhenAnEmailSetupIsInitiated_ThenTheSendStaysChargedAndTheRetryIsRefused()
    {
        // Given a person at their first setup, and the save that records the Email method, which follows the
        // mail, failing
        var person = await SeedPersonAsync("send-kept-save");
        var before = await SeedBudgetInUseAsync(person);
        var fault = new FailingCommand("UPDATE", Configurations, transient: true);
        using var api = StartApi(fault);
        api.Host.Authorize(TestTokens.For(person.PublicId, (int)Roles.SystemAdmin));

        // When (UC-36)
        using var failed = await EnableAsync(api);

        // Then it answers its failure, and the code was mailed
        Assert.True(fault.Fired);
        await AssertTemporarilyUnavailableAsync(failed);
        Assert.Single(api.Mailed(person.Email));

        // And the send stays charged: asked again, it is refused
        await AssertTheSendStaysChargedAsync(api, person, before);
    }

    // The return itself.

    [FunctionalFact]
    public async Task GivenTheReturnOfTheSendFails_WhenAnEmailSetupsCodeCannotBeStored_ThenItStillAnswersItsFailureAndTheReturnsIsLogged()
    {
        // Given a person at their first setup, the insert of their code failing, and then the write that gives
        // the send back failing too: the second write of the budget's columns, the reservation being the first
        var person = await SeedPersonAsync("send-back-fails");
        var before = await SeedBudgetInUseAsync(person);
        var fault = new FailingCommand("INSERT", Codes, transient: true);
        var undo = new FailingCommand("UPDATE", "person", occurrence: 2, containing: Reservation);
        using var api = StartApi(fault, undo);
        api.Host.Authorize(TestTokens.For(person.PublicId, (int)Roles.SystemAdmin));

        // When (UC-36)
        using var failed = await EnableAsync(api);

        // Then it answers the failure of the code, not of the return
        Assert.True(fault.Fired);
        Assert.True(undo.Fired, "No second write of the budget's columns was made: the send was not given back.");
        await AssertTemporarilyUnavailableAsync(failed);
        Assert.Empty(api.Mailed(person.Email));
        Assert.Empty(api.Unhandled.Entries);

        // And the failed return is logged once, at Error, with its cause and without the address (NFR-22)
        var (level, message) = Assert.Single(api.Setup.Entries);
        Assert.Equal(LogLevel.Error, level);
        Assert.StartsWith(NotGivenBack, message);
        Assert.DoesNotContain("@", message);
        Assert.IsType<InjectedDatabaseFault>(Assert.Single(api.Setup.Exceptions).GetBaseException());

        // And the send stays charged, as it did before there was a return: asked again, it is refused
        await AssertTheSendStaysChargedAsync(api, person, before);
    }

    [FunctionalFact]
    public async Task GivenTwoSetupsOfOnePersonOverlapWithNoCooldown_WhenTheFirstFailsOnceTheSecondHasReserved_ThenTheSecondsSendIsNotGivenBack()
    {
        // Given a deployment with the cooldown off, and a person's first setup held once it has reserved its
        // send, before it creates the pending configuration
        var person = await SeedPersonAsync("send-back-overlap");
        var before = await SeedBudgetInUseAsync(person);
        var hold = new PauseAfter("UPDATE heimdall.person", Reservation);
        using var api = StartApi(new AdminEmailOptions { Cooldown = TimeSpan.Zero }, hold);
        api.Host.Authorize(TestTokens.For(person.PublicId, (int)Roles.SystemAdmin));
        var first = EnableAsync(api);
        await ReachedAsync(hold, first);
        var reserved = await BudgetAsync(person);
        Assert.Equal(before.Sent + 1, reserved.Sent);

        // When the same person's second setup goes through meanwhile: it reserves a send of its own, creates
        // the configuration and mails its code
        using var second = await EnableAsync(api);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var kept = await BudgetAsync(person);
        Assert.Equal(before.Sent + 2, kept.Sent);

        // And the first goes on, and fails: the person's one configuration exists by now
        hold.Resume();
        using var failed = await first.WaitAsync(s_bound);
        Assert.Equal(HttpStatusCode.Conflict, failed.StatusCode);

        // Then the first gives nothing back: the budget is no longer as its reservation left it, and what
        // stands on it is the second's send, which was mailed
        Assert.Equal(kept, await BudgetAsync(person));
        var mail = Assert.Single(api.Mailed(person.Email));
        var (level, message) = Assert.Single(api.Setup.Entries);
        Assert.Equal(LogLevel.Warning, level);
        Assert.StartsWith(NotGivenBack, message);

        // And the second's code confirms the setup (UC-37)
        await AssertConfirmsAsync(api, person, mail.Code);
    }

    private static Task<HttpResponseMessage> EnableAsync(Api api) =>
        api.Host.Client.PostAsJsonAsync(
            "/api/auth/2fa/enable", new { methods = new[] { "Email" }, currentPassword = Seeds.Password });

    /// <summary>
    ///     The envelope of a failed write the database may accept later, which a deadlock's victim and a commit
    ///     that fails for a temporary reason are answered with too (NFR-33, #413).
    /// </summary>
    private static async Task AssertTemporarilyUnavailableAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(HttpStatusCode.ServiceUnavailable == response.StatusCode, $"{(int)response.StatusCode}: {body}");

        var envelope = JsonDocument.Parse(body).RootElement;
        Assert.Equal(JsonValueKind.Null, envelope.GetProperty("data").ValueKind);
        Assert.Equal(
            [RelationalErrors.TransientMessage], envelope.GetProperty("errors").EnumerateArray().Select(x => x.GetString()));
        Assert.False(envelope.GetProperty("success").GetBoolean());
    }

    /// <summary>
    ///     The same request sent again, inside what would be the cooldown of the send given back: it is admitted,
    ///     mails one code and charges it to the window that was open, and that code confirms the setup (UC-37).
    /// </summary>
    private async Task AssertTheRetryGoesThroughAsync(Api api, Person person, Budget before) =>
        await AssertConfirmsAsync(api, person, (await AssertTheRetryIsAdmittedAsync(api, person, before)).Code);

    /// <summary>
    ///     The first half of <see cref="AssertTheRetryGoesThroughAsync" />: the retry is admitted, mails one code,
    ///     returned, and charges it to the window that was open.
    /// </summary>
    private async Task<Mail> AssertTheRetryIsAdmittedAsync(Api api, Person person, Budget before)
    {
        var sentAt = DateTime.UtcNow.AddSeconds(-1);

        using var retry = await EnableAsync(api);
        var body = await retry.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.OK == retry.StatusCode, $"{(int)retry.StatusCode}: {body}");

        var mail = Assert.Single(api.Mailed(person.Email));
        var charged = await BudgetAsync(person);
        Assert.Equal(before.Sent + 1, charged.Sent);
        Assert.Equal(before.WindowEndsAt, charged.WindowEndsAt);
        Assert.InRange(charged.LastSentAt!.Value, sentAt, DateTime.UtcNow.AddSeconds(1));

        return mail;
    }

    private async Task AssertConfirmsAsync(Api api, Person person, string code)
    {
        using var confirmation = await api.Host.Client.PostAsJsonAsync("/api/auth/2fa/confirm", new { emailCode = code });
        var body = await confirmation.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.OK == confirmation.StatusCode, $"{(int)confirmation.StatusCode}: {body}");
        Assert.True((await ConfigurationAsync(person)).IsActive);
    }

    /// <summary>
    ///     What a send that was made, or may have been, leaves: one more in the window that was open, stamped
    ///     now, and the same request refused inside the cooldown (AF-36f) with nothing more mailed.
    /// </summary>
    private async Task AssertTheSendStaysChargedAsync(Api api, Person person, Budget before)
    {
        var charged = await BudgetAsync(person);
        Assert.Equal(before.Sent + 1, charged.Sent);
        Assert.Equal(before.WindowEndsAt, charged.WindowEndsAt);
        Assert.True(charged.LastSentAt > before.LastSentAt);

        var mailed = api.Mailed(person.Email).Count;
        using var retry = await EnableAsync(api);
        var body = await retry.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.TooManyRequests == retry.StatusCode, $"{(int)retry.StatusCode}: {body}");
        Assert.Contains(AuthMessages.EmailSentRecently, body);
        Assert.Equal(mailed, api.Mailed(person.Email).Count);
        Assert.Equal(charged, await BudgetAsync(person));
    }

    private static async Task ReachedAsync(PauseAfter hold, Task request)
    {
        await Task.WhenAny(hold.Reached, request).WaitAsync(s_bound);
        Assert.True(hold.Reached.IsCompleted, "The request ended before it reached the statement it is held after.");
    }

    private Task<Person> SeedPersonAsync(string emailPrefix) =>
        Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = emailPrefix });

    /// <summary>
    ///     Gives the person a budget in use: two sends in a window that ends in ten hours, the last two hours
    ///     ago, well out of the cooldown. Returned as the database stored it.
    /// </summary>
    private async Task<Budget> SeedBudgetInUseAsync(Person person)
    {
        var now = DateTime.UtcNow;

        await using (var context = db.CreateContext())
        {
            await context.Persons
                .Where(x => x.Id == person.Id)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(x => x.AccountEmailsSent, 2)
                    .SetProperty(x => x.AccountEmailWindowEndsAt, now.AddHours(10))
                    .SetProperty(x => x.AccountEmailLastSentAt, now.AddHours(-2)));
        }

        return await BudgetAsync(person);
    }

    private async Task<Budget> BudgetAsync(Person person)
    {
        await using var context = db.CreateContext();

        return await context.Persons.AsNoTracking()
            .Where(x => x.Id == person.Id)
            .Select(x => new Budget(x.AccountEmailsSent, x.AccountEmailWindowEndsAt, x.AccountEmailLastSentAt))
            .SingleAsync();
    }

    /// <summary>
    ///     A pending setup with the email method, as an earlier request left it, and the one live code the person
    ///     holds, <see cref="FirstCode" />, seeded since a mailed code's plaintext is never stored.
    /// </summary>
    private async Task<TwoFactorAuth> SeedPendingSetupAsync(Person person)
    {
        await using var context = db.CreateContext();

        var configuration = new TwoFactorAuth { PersonId = person.Id, IsActive = false, EmailEnabled = true };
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

        return configuration;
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

    /// <summary>The three columns of a person's account-email budget, as the database holds them.</summary>
    private sealed record Budget(int Sent, DateTime? WindowEndsAt, DateTime? LastSentAt);

    private sealed record Mail(string Email, string Code);

    /// <summary>Stands where the code sender does: keeps what it is handed, and throws after that when told to.</summary>
    private sealed class RecordingCodeSender : ITwoFactorEmailSender
    {
        public ConcurrentQueue<Mail> Sent { get; } = new();

        public bool Throws { get; set; }

        public Task SendAsync(string email, string code, EmailSender? sender)
        {
            Sent.Enqueue(new Mail(email, code));

            return Throws ? throw new InvalidOperationException("The sender failed.") : Task.CompletedTask;
        }
    }

    private static Api StartApi(params IInterceptor[] interceptors) => StartApi(null, interceptors);

    /// <summary>
    ///     A host whose every context carries <paramref name="interceptors" />, whose codes go to a recorder, and
    ///     whose loggers that could write of the failure are recorded: the setup's handler, the exception
    ///     middleware and the filter that logs a 5xx. With <paramref name="emailOptions" />, a deployment whose
    ///     cooldown is not the default.
    /// </summary>
    private static Api StartApi(AdminEmailOptions? emailOptions, params IInterceptor[] interceptors)
    {
        var codes = new RecordingCodeSender();
        var setup = new RecordingLogger<EnableTwoFactorAuthCommandHandler>();
        var answered = new RecordingLogger<ServerErrorLoggingFilter>();
        var unhandled = new RecordingLogger<ExceptionMiddleware>();
        var host = WebApiHost<Program>.Start(new WebApiHostOptions
        {
            EnvironmentName = "local",
            ConfigureServices = services =>
            {
                services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(interceptors));
                services.AddSingleton<ITwoFactorEmailSender>(codes);
                services.AddSingleton<ILogger<EnableTwoFactorAuthCommandHandler>>(setup);
                services.AddSingleton<ILogger<ServerErrorLoggingFilter>>(answered);
                services.AddSingleton<ILogger<ExceptionMiddleware>>(unhandled);

                if (emailOptions is not null)
                {
                    services.AddSingleton(emailOptions);
                }
            }
        });

        return new Api(host, codes, setup, answered, unhandled);
    }

    private sealed record Api(
        WebApiHost<Program> Host,
        RecordingCodeSender Codes,
        RecordingLogger<EnableTwoFactorAuthCommandHandler> Setup,
        RecordingLogger<ServerErrorLoggingFilter> Answered,
        RecordingLogger<ExceptionMiddleware> Unhandled) : IDisposable
    {
        public IReadOnlyList<Mail> Mailed(string email) =>
            [.. Codes.Sent.Where(mail => string.Equals(mail.Email, email, StringComparison.OrdinalIgnoreCase))];

        public void Dispose() => Host.Dispose();
    }
}
