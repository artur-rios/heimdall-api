using System.Net;
using ArturRios.Configuration.Enums;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Data.Persistence;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Output;
using ArturRios.Util.Http;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for the per-person account-email budget (FR-PE-16) against PostgreSQL: the account
// emails a person's own requests can have sent — a resent verification link, a two-factor setup code,
// the notice an own email change sends to the address it leaves — at most one per cooldown and five a
// day. The reservation is one conditional UPDATE on the person row, so what matters is what a burst
// gets, what the daily cap answers, and that switching an address back and forth is bounded. And the write
// that gives back a send that mailed nothing (#414): it puts the budget back exactly, and only ever gives back
// the reservation it is told, whatever runs beside it.
[Collection(nameof(FunctionalCollection))]
public class AccountEmailBudgetTests(PostgresFixture db) : WebApiTest<Program>(EnvironmentType.Local)
{
    private const string Password = Seeds.Password;

    private async Task<Person> ReloadAsync(Person person)
    {
        await using var context = db.CreateContext();
        return await context.Persons.AsNoTracking().SingleAsync(x => x.Id == person.Id);
    }

    /// <summary>Writes the budget columns directly — the mapping ignores them on a whole-row save.</summary>
    private async Task SetBudgetAsync(Person person, int sent, DateTime? windowEndsAt, DateTime? lastSentAt)
    {
        await using var context = db.CreateContext();
        await context.Persons
            .Where(x => x.Id == person.Id)
            .ExecuteUpdateAsync(set => set
                .SetProperty(x => x.AccountEmailsSent, sent)
                .SetProperty(x => x.AccountEmailWindowEndsAt, windowEndsAt)
                .SetProperty(x => x.AccountEmailLastSentAt, lastSentAt));
    }

    private void ActAs(Person person)
    {
        Gateway.Client.DefaultRequestHeaders.Remove("Authorization");
        Authorize(TestTokens.For(person.PublicId, (int)person.RoleId));
    }

    private Task<HttpOutput<DataOutput<ResendVerificationEmailCommandOutput?>?>> ResendAsync() =>
        Gateway.PostAsync<DataOutput<ResendVerificationEmailCommandOutput?>>("/api/auth/resend-verification", new { });

    private Task<HttpOutput<DataOutput<UpdatePersonCommandOutput?>?>> ChangeEmailAsync(Person person, string email) =>
        Gateway.PutAsync<DataOutput<UpdatePersonCommandOutput?>>(
            $"/api/persons/{person.PublicId}",
            new UpdatePersonCommand { Name = person.Name, Email = email, CurrentPassword = Password });

    [FunctionalFact]
    public async Task GivenTenSimultaneousReservationsAndNoCooldown_WhenReserved_ThenExactlyTheDailyCapIsAdmitted()
    {
        // Given ten reservations released together, each on its own connection and its own copy of the
        // row, with the cooldown off so only the count can refuse them
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "burst-cap", EmailVerified = false });
        var now = DateTime.UtcNow;
        using var start = new ManualResetEventSlim(false);

        var reservations = Enumerable.Range(0, 10)
            .Select(_ => Task.Run(async () =>
            {
                await using var context = db.CreateContext();
                var copy = await context.Persons.SingleAsync(x => x.Id == person.Id);
                start.Wait();

                return await new AtomicWrites(context).TryReserveAccountEmailAsync(
                    copy, AccountEmailBudget.MaxPerDay, now, now, now + AccountEmailBudget.Window);
            }))
            .ToList();

        // When
        start.Set();
        var outcomes = await Task.WhenAll(reservations);

        // Then — five, and the rest told why
        Assert.Equal(AccountEmailBudget.MaxPerDay, outcomes.Count(x => x == AccountEmailReservation.Reserved));
        Assert.All(outcomes.Where(x => x != AccountEmailReservation.Reserved),
            outcome => Assert.Equal(AccountEmailReservation.DailyLimitReached, outcome));
        Assert.Equal(AccountEmailBudget.MaxPerDay, (await ReloadAsync(person)).AccountEmailsSent);
    }

    [FunctionalFact]
    public async Task GivenTenSimultaneousResends_WhenPosted_ThenExactlyOneLinkIsSent()
    {
        // Given — a burst that every request of used to pass a read-first cooldown together
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "burst-resend", EmailVerified = false });
        ActAs(person);

        // When
        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => ResendAsync()));

        // Then — one sent, nine refused by the cooldown, and one link issued
        Assert.Equal(1, responses.Count(x => x.StatusCode == HttpStatusCode.OK));
        Assert.All(responses.Where(x => x.StatusCode != HttpStatusCode.OK), response =>
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
            Assert.Contains(AuthMessages.EmailSentRecently, response.Body!.Errors);
        });

        await using var context = db.CreateContext();
        Assert.Equal(1, await context.EmailVerificationTokens.CountAsync(x => x.PersonId == person.Id));
        Assert.Equal(1, (await ReloadAsync(person)).AccountEmailsSent);
    }

    [FunctionalFact]
    public async Task GivenTheDaysAccountEmailsAreSpent_WhenPostResendVerification_ThenTooManyRequestsWithTheDailyLimit()
    {
        // Given five sends in an open window, the last two hours ago — well out of the cooldown
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "daily-cap", EmailVerified = false });
        await SetBudgetAsync(person, AccountEmailBudget.MaxPerDay, DateTime.UtcNow.AddHours(10), DateTime.UtcNow.AddHours(-2));
        ActAs(person);

        // When
        var response = await ResendAsync();

        // Then
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Contains(AuthMessages.AccountEmailLimitReached, response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenAnAddressSwitchedAway_WhenSwitchedBackAtOnce_ThenTooManyRequestsAndTheAddressStays()
    {
        // Given an own change away from the victim's address, which mails the victim a notice
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "switch" });
        var victim = person.Email;
        var elsewhere = Seeds.UniqueEmail("elsewhere");
        ActAs(person);

        var away = await ChangeEmailAsync(person, elsewhere);
        Assert.Equal(HttpStatusCode.OK, away.StatusCode);

        // When switching straight back — the change rotated the stamp, so with a fresh token
        ActAs(person);
        var back = await ChangeEmailAsync(person, victim);

        // Then — within the cooldown: refused, nothing changed, nobody mailed
        Assert.Equal(HttpStatusCode.TooManyRequests, back.StatusCode);
        Assert.Contains(AuthMessages.EmailSentRecently, back.Body!.Errors);
        Assert.Equal(elsewhere, (await ReloadAsync(person)).Email);
    }

    [FunctionalFact]
    public async Task GivenTheDaysAccountEmailsAreSpent_WhenChangingOwnEmail_ThenTooManyRequestsWithTheDailyLimit()
    {
        // Given — a day of switching already spent
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "switch-cap" });
        await SetBudgetAsync(person, AccountEmailBudget.MaxPerDay, DateTime.UtcNow.AddHours(10), DateTime.UtcNow.AddHours(-2));
        ActAs(person);

        // When
        var response = await ChangeEmailAsync(person, Seeds.UniqueEmail("sixth"));

        // Then
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Contains(AuthMessages.AccountEmailLimitReached, response.Body!.Errors);
        Assert.Equal(person.Email, (await ReloadAsync(person)).Email);
    }

    [FunctionalFact]
    public async Task GivenTheDaysAccountEmailsAreSpent_WhenPostResendVerification_ThenRetryAfterNamesTheWindowsEnd()
    {
        // Given a window ending in ten hours
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "daily-cap-retry", EmailVerified = false });
        await SetBudgetAsync(person, AccountEmailBudget.MaxPerDay, DateTime.UtcNow.AddHours(10), DateTime.UtcNow.AddHours(-2));
        ActAs(person);

        // When
        using var response = await Gateway.Client.PostAsync(
            "/api/auth/resend-verification", System.Net.Http.Json.JsonContent.Create(new { }));

        // Then — the seconds until the window ends, so a client need not wait until "tomorrow"
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.NotNull(response.Headers.RetryAfter?.Delta);
        Assert.InRange(response.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 10 * 3600 - 120, 10 * 3600);
    }

    [FunctionalFact]
    public async Task GivenThePersonVanishedBeforeTheReservation_WhenReserved_ThenItIsRefusedWithoutAnError()
    {
        // Given a copy of a person whose row is then hard deleted (UC-10) before the write
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "vanished", EmailVerified = false });
        await using var context = db.CreateContext();
        var copy = await context.Persons.SingleAsync(x => x.Id == person.Id);

        await using (var other = db.CreateContext())
        {
            await other.Persons.Where(x => x.Id == person.Id).ExecuteDeleteAsync();
        }

        // When
        var now = DateTime.UtcNow;
        var outcome = await new AtomicWrites(context).TryReserveAccountEmailAsync(
            copy, AccountEmailBudget.MaxPerDay, now, now, now + AccountEmailBudget.Window);

        // Then — a refusal, never a send, and no exception for the caller to turn into a 500
        Assert.NotEqual(AccountEmailReservation.Reserved, outcome);
    }

    // The return of a reserved send (FR-PE-16, #414).

    private static readonly TimeSpan s_cooldown = TimeSpan.FromSeconds(AdminEmailOptions.DefaultCooldownSeconds);

    private async Task<AccountEmailBudgetState> BudgetAsync(Person person) =>
        AccountEmailBudgetState.Of(await ReloadAsync(person));

    /// <summary>
    ///     The budget as the database keeps what an instance holds: to the microsecond, where the stamp a
    ///     reservation sets on its instance has the clock's hundred nanoseconds.
    /// </summary>
    private static AccountEmailBudgetState AsStored(AccountEmailBudgetState budget) =>
        new(budget.Sent, AsStored(budget.WindowEndsAt), AsStored(budget.LastSentAt));

    private static DateTime? AsStored(DateTime? value) =>
        value is { } at ? new DateTime(at.Ticks - (at.Ticks % TimeSpan.TicksPerMicrosecond), DateTimeKind.Utc) : null;

    /// <summary>A context of its own as the runtime login, as each request of the API has.</summary>
    private AppDbContext Runtime(params IInterceptor[] interceptors) =>
        PostgresFixture.CreateContext(db.RuntimeConnectionString, interceptors);

    /// <summary>
    ///     One reservation, made as a request makes it: on a copy of the row read just before, with the budget
    ///     the copy held before and after, which is what giving it back takes.
    /// </summary>
    private static async Task<(AccountEmailReservation Outcome, Person Copy, AccountEmailBudgetState Reserved, AccountEmailBudgetState Replaced)>
        ReserveAsync(AppDbContext context, Person person, TimeSpan cooldown)
    {
        var copy = await context.Persons.SingleAsync(x => x.Id == person.Id);
        var replaced = AccountEmailBudgetState.Of(copy);
        var now = DateTime.UtcNow;
        var outcome = await new AtomicWrites(context).TryReserveAccountEmailAsync(
            copy, AccountEmailBudget.MaxPerDay, now, now - cooldown, now + AccountEmailBudget.Window);

        return (outcome, copy, AccountEmailBudgetState.Of(copy), replaced);
    }

    [FunctionalTheory]
    [InlineData(0, null, null)]
    [InlineData(2, 10, -2)]
    [InlineData(5, -1, -3)]
    public async Task GivenAReservationNothingWasMailedFor_WhenItIsReturned_ThenTheBudgetIsExactlyWhatItWasAndTheNextIsAdmittedAtOnce(
        int sent, int? windowEndsInHours, int? lastSentHoursAgo)
    {
        // Given a budget never used, in use, or spent in a window that has ended; and one send reserved on it
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "return-exact" });
        await SetBudgetAsync(
            person, sent,
            windowEndsInHours is { } ends ? DateTime.UtcNow.AddHours(ends) : null,
            lastSentHoursAgo is { } ago ? DateTime.UtcNow.AddHours(ago) : null);
        var before = await BudgetAsync(person);
        await using var context = Runtime();
        var (outcome, copy, reserved, replaced) = await ReserveAsync(context, person, s_cooldown);
        Assert.Equal(AccountEmailReservation.Reserved, outcome);
        Assert.Equal(AsStored(reserved), await BudgetAsync(person));
        Assert.NotEqual(before, AsStored(reserved));

        // When
        var returned = await new AtomicWrites(context).TryReturnAccountEmailAsync(copy, reserved, replaced);

        // Then the row, and the instance, hold what they held before the reservation
        Assert.True(returned);
        Assert.Equal(before, await BudgetAsync(person));
        Assert.Equal(before, AccountEmailBudgetState.Of(copy));

        // And the same person's next request is admitted at once, inside what was the cooldown of the send
        // given back
        await using var next = Runtime();
        Assert.Equal(AccountEmailReservation.Reserved, (await ReserveAsync(next, person, s_cooldown)).Outcome);
    }

    [FunctionalFact]
    public async Task GivenALaterReservationStandsOnIt_WhenAReservationIsReturned_ThenNothingIsGivenBackUntilTheLaterOneIs()
    {
        // Given two reservations of one person, the second made with the cooldown off
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "return-later" });
        await SetBudgetAsync(person, 2, DateTime.UtcNow.AddHours(10), DateTime.UtcNow.AddHours(-2));
        var before = await BudgetAsync(person);
        await using var firstContext = Runtime();
        await using var secondContext = Runtime();
        var first = await ReserveAsync(firstContext, person, s_cooldown);
        var second = await ReserveAsync(secondContext, person, TimeSpan.Zero);
        Assert.Equal(AccountEmailReservation.Reserved, first.Outcome);
        Assert.Equal(AccountEmailReservation.Reserved, second.Outcome);
        Assert.Equal(before.Sent + 2, second.Reserved.Sent);

        // When the first is returned: the row is no longer as it left it
        var early = await new AtomicWrites(firstContext).TryReturnAccountEmailAsync(first.Copy, first.Reserved, first.Replaced);

        // Then nothing is given back, and the second's send stands
        Assert.False(early);
        Assert.Equal(AsStored(second.Reserved), await BudgetAsync(person));

        // And once the second is returned, the row is as the first left it, and the first can be returned: once
        Assert.True(await new AtomicWrites(secondContext).TryReturnAccountEmailAsync(second.Copy, second.Reserved, second.Replaced));
        Assert.Equal(AsStored(first.Reserved), await BudgetAsync(person));
        Assert.True(await new AtomicWrites(firstContext).TryReturnAccountEmailAsync(first.Copy, first.Reserved, first.Replaced));
        Assert.Equal(before, await BudgetAsync(person));
        Assert.False(await new AtomicWrites(firstContext).TryReturnAccountEmailAsync(first.Copy, first.Reserved, first.Replaced));
        Assert.Equal(before, await BudgetAsync(person));
    }

    [FunctionalFact]
    public async Task GivenAReservationHeldInItsTransaction_WhenAnEarlierReservationIsReturned_ThenTheReturnWaitsAndGivesNothingBack()
    {
        // Given one send reserved and committed, and a second reservation of the same person, made with the
        // cooldown off, held in its transaction once it has written the row: it holds the row's lock
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "return-waits" });
        await SetBudgetAsync(person, 2, DateTime.UtcNow.AddHours(10), DateTime.UtcNow.AddHours(-2));
        var before = await BudgetAsync(person);
        await using var firstContext = Runtime();
        var first = await ReserveAsync(firstContext, person, s_cooldown);
        Assert.Equal(AccountEmailReservation.Reserved, first.Outcome);
        var hold = new PauseAfter("UPDATE heimdall.person", "account_email_last_sent_at");
        await using var held = Runtime(hold);

        // When the first is returned while the second is about to commit
        var (later, returned, blocked) = await LockWaits.OverlapAsync(
            db, hold,
            async () =>
            {
                await using var transaction = await new WriteTransactions(held).BeginAsync();
                var reservation = await ReserveAsync(held, person, TimeSpan.Zero);
                await transaction.CommitAsync();

                return reservation;
            },
            firstContext,
            () => new AtomicWrites(firstContext).TryReturnAccountEmailAsync(first.Copy, first.Reserved, first.Replaced));

        // Then the return waited for the row, read it again as the second left it, and gave nothing back
        Assert.True(blocked);
        Assert.Equal(AccountEmailReservation.Reserved, later.Outcome);
        Assert.False(returned);
        var kept = await BudgetAsync(person);
        Assert.Equal(AsStored(later.Reserved), kept);
        Assert.Equal(before.Sent + 2, kept.Sent);
    }

    [FunctionalFact]
    public async Task GivenAReturnHeldInItsTransaction_WhenTheSamePersonReservesInsideTheCooldown_ThenItIsRefusedWithoutWaitingAndAdmittedOnceTheReturnIsKept()
    {
        // Given one send reserved and committed, and its return held in a transaction once it has written the
        // row: until it commits, every other session reads the send as reserved a moment ago
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "return-held" });
        await SetBudgetAsync(person, 2, DateTime.UtcNow.AddHours(10), DateTime.UtcNow.AddHours(-2));
        var before = await BudgetAsync(person);
        var hold = new PauseAfter("UPDATE heimdall.person", "account_emails_sent = @");
        await using var held = Runtime(hold);
        var first = await ReserveAsync(held, person, s_cooldown);
        Assert.Equal(AccountEmailReservation.Reserved, first.Outcome);
        Assert.False(hold.Reached.IsCompleted, "The hold took the reservation for the return.");
        await using var other = Runtime();

        // When the same person's next request reserves, with the cooldown on, while the return is about to commit
        var (returned, early, blocked) = await LockWaits.OverlapAsync(
            db, hold,
            async () =>
            {
                await using var transaction = await new WriteTransactions(held).BeginAsync();
                var given = await new AtomicWrites(held).TryReturnAccountEmailAsync(first.Copy, first.Reserved, first.Replaced);
                await transaction.CommitAsync();

                return given;
            },
            other,
            async () => (await ReserveAsync(other, person, s_cooldown)).Outcome);

        // Then it did not wait for the return: the send was still reserved as far as it could read, so it was
        // refused, as it would have been a moment earlier. A send is never admitted on a return not yet kept
        Assert.False(blocked);
        Assert.Equal(AccountEmailReservation.CoolingDown, early);
        Assert.True(returned);
        Assert.Equal(before, await BudgetAsync(person));

        // And once the return is kept, the next request is admitted, and the one send counted is its own
        Assert.Equal(AccountEmailReservation.Reserved, (await ReserveAsync(other, person, s_cooldown)).Outcome);
        var kept = await BudgetAsync(person);
        Assert.Equal(before.Sent + 1, kept.Sent);
        Assert.Equal(before.WindowEndsAt, kept.WindowEndsAt);
    }

    [FunctionalFact]
    public async Task GivenTenSimultaneousReservationsEachReturnedAtOnce_WhenTheyRace_ThenTheCountIsExactlyTheSendsNotGivenBack()
    {
        // Given ten requests released together, each on its own connection and its own copy of the row, with
        // the cooldown off: each reserves a send and, if it got one, gives it back
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "return-burst" });
        var now = DateTime.UtcNow;
        using var start = new ManualResetEventSlim(false);

        var requests = Enumerable.Range(0, 10)
            .Select(_ => Task.Run(async () =>
            {
                await using var context = Runtime();
                var copy = await context.Persons.SingleAsync(x => x.Id == person.Id);
                var replaced = AccountEmailBudgetState.Of(copy);
                var writes = new AtomicWrites(context);
                start.Wait();

                var reserved = await writes.TryReserveAccountEmailAsync(
                    copy, AccountEmailBudget.MaxPerDay, now, now, now + AccountEmailBudget.Window) == AccountEmailReservation.Reserved;

                return (Reserved: reserved,
                    Returned: reserved && await writes.TryReturnAccountEmailAsync(copy, AccountEmailBudgetState.Of(copy), replaced));
            }))
            .ToList();

        // When
        start.Set();
        var outcomes = await Task.WhenAll(requests);

        // Then every send reserved and not given back is counted, and no other: a return took back its own
        // reservation or nothing, so the count is neither below what stands nor above it
        var standing = outcomes.Count(x => x.Reserved && !x.Returned);
        Assert.Contains(outcomes, x => x.Reserved);
        Assert.InRange(standing, 0, AccountEmailBudget.MaxPerDay);
        var budget = await BudgetAsync(person);

        if (standing == 0)
        {
            // Every one was given back, the last of them to a row nothing had ever been sent on
            Assert.Equal(new AccountEmailBudgetState(0, null, null), budget);
        }
        else
        {
            Assert.Equal(standing, budget.Sent);
        }
    }
}
