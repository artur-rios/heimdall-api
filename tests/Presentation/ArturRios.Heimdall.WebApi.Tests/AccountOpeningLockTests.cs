using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     The opening of an account for a Scope Admin (UC-80, FR-BI-09) beside that person's deletion (#411), through
///     HTTP, against the real database and as the runtime login. The opening read the person (live, a Scope Admin,
///     no account) and then inserted the account, with no transaction and no lock. A deletion takes its locks on
///     the accounts it finds when it reads them, so an account inserted after that was not among them. A logical
///     deletion (UC-09) or an erasure request (UC-42) that ran between the opening's read and its insert left an
///     account in force, on its free plan, to a deleted person, where it takes a holder's account off its plan
///     (FR-BI-07), and the anonymisation pass left one to a person it had erased. A hard deletion (UC-10) that had
///     read the person's accounts for the last time left the account with no holder and no scope, which nothing
///     removes; one that ran between the read and the insert had the opening answered <c>409</c> for the foreign
///     key it broke; and one that took the account just inserted had the opening answered <c>500</c>, for the
///     account it could no longer read back.
/// </summary>
/// <remarks>
///     The opening now takes the lock every deletion of a person takes first, the System Admin set's
///     (<c>IInvariantLocks</c>, <c>LockedPerson</c>), in a transaction of its own, and reads the person under it.
///     The two run one after the other: a deletion that follows finds the account and treats it as any account of
///     the person, and an opening that follows a deletion answers AF-80a, "Person not found."
///     <para>
///         The overlap is made, not hoped for, with the machinery of <see cref="LockOrderTests" />: one request is
///         held just after a statement (<see cref="PauseAfter" />), and the other is seen waiting on it in
///         <c>pg_stat_activity</c>, or finished, before the first goes on.
///     </para>
/// </remarks>
[Collection(nameof(FunctionalCollection))]
public class AccountOpeningLockTests(PostgresFixture db)
{
    private const string LogicalDeletion = "UC-09";
    private const string HardDeletion = "UC-10";
    private const string ErasureRequest = "UC-42";

    /// <summary>The opening's read of the person and of whether they hold an account.</summary>
    private const string PersonRead = "SELECT";
    private const string PersonReadJoin = "LEFT JOIN heimdall.customer_account";

    /// <summary>The opening's insert, in its transaction and not yet committed.</summary>
    private const string AccountInsert = "INSERT INTO heimdall.customer_account";

    [FunctionalTheory]
    [InlineData(LogicalDeletion, PersonRead, PersonReadJoin)]
    [InlineData(LogicalDeletion, AccountInsert, null)]
    [InlineData(HardDeletion, PersonRead, PersonReadJoin)]
    [InlineData(HardDeletion, AccountInsert, null)]
    [InlineData(ErasureRequest, PersonRead, PersonReadJoin)]
    [InlineData(ErasureRequest, AccountInsert, null)]
    public async Task GivenAnAccountOpeningNotYetCommitted_WhenThePersonIsDeleted_ThenTheDeletionWaitsAndTakesTheAccountWithThem(
        string useCase, string heldAfter, string? containing)
    {
        // Given a Scope Admin who holds no account, and the opening of one for them on a free plan (UC-80), held
        // once it has read them, or once it has inserted the account, and not yet committed
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        var hold = new PauseAfter(heldAfter, containing);
        using var host = StartApi(hold);
        var opening = OpenAsync(host, person, plan: "growth");
        await ReachedAsync(hold, opening);

        // When the person is deleted before the opening commits
        var deletion = DeleteAsync(host, useCase, person);
        var waited = await LockWaits.WaitForLockWaiterOrDoneAsync(db, hold.Pid, deletion);
        hold.Resume();
        using var opened = await opening;
        using var deleted = await deletion;

        // Then the account was opened, and the deletion, which waited for it, took it with the person as it takes
        // any account of theirs: off its plan beside a logical deletion (FR-BI-07), gone beside a hard one
        var openedBody = await opened.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.Created == opened.StatusCode, $"The opening: {(int)opened.StatusCode}: {openedBody}");
        Assert.True(
            HttpStatusCode.OK == deleted.StatusCode,
            $"The deletion: {(int)deleted.StatusCode}: {await deleted.Content.ReadAsStringAsync()}");
        var account = await AccountAsync(OpenedId(openedBody));
        var left = await PersonAsync(person);

        if (useCase == HardDeletion)
        {
            Assert.Null(left);
            Assert.True(account is null, $"An account was left behind, its holder: {Holder(account)}.");
        }
        else
        {
            Assert.True(left!.IsDeleted);
            Assert.Equal(useCase == ErasureRequest, left.ErasureRequestedAt is not null);
            Assert.NotNull(account);
            Assert.Equal(person.Id, account.PersonId);
            Assert.True(
                account is { Status: CustomerAccountStatuses.NoPlan, PlanId: null, IsComplimentary: false },
                $"An account in force was left to a deleted person: {account.Status}, plan {account.PlanId}.");
        }

        Assert.True(waited, "The deletion never waited for the opening of the account.");
    }

    [FunctionalTheory]
    [InlineData(LogicalDeletion, "UPDATE heimdall.person", "deletion_kind")]
    [InlineData(HardDeletion, "SELECT 1 FROM heimdall.registration_invitation", null)]
    [InlineData(HardDeletion, "INSERT INTO heimdall.erased_subject", null)]
    [InlineData(ErasureRequest, "UPDATE heimdall.person", "erasure_requested_at")]
    public async Task GivenAPersonsDeletionNotYetCommitted_WhenAnAccountIsOpenedForThem_ThenItWaitsAndAnswersPersonNotFound(
        string useCase, string heldAfter, string? containing)
    {
        // Given a Scope Admin who holds no account, and their deletion held under its locks and not yet committed:
        // after its guard has read that they hold none (FR-BI-18), or, for the second hard deletion, after it has
        // looked for their account the last time
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        var hold = new PauseAfter(heldAfter, containing);
        using var host = StartApi(hold);
        var deletion = DeleteAsync(host, useCase, person);
        await ReachedAsync(hold, deletion);

        // When a System Admin opens an account for them (UC-80) before the deletion commits
        var opening = OpenAsync(host, person, plan: "growth");
        var waited = await LockWaits.WaitForLockWaiterOrDoneAsync(db, hold.Pid, opening);
        hold.Resume();
        using var deleted = await deletion;
        using var refused = await opening;

        // Then the deletion went through, and the opening, which waited for it, is answered as for a person who
        // is gone (AF-80a): no account is left naming them
        var refusedBody = await refused.Content.ReadAsStringAsync();
        Assert.True(
            HttpStatusCode.OK == deleted.StatusCode,
            $"The deletion: {(int)deleted.StatusCode}: {await deleted.Content.ReadAsStringAsync()}");
        var leftBehind = refused.StatusCode == HttpStatusCode.Created ? await AccountAsync(OpenedId(refusedBody)) : null;
        Assert.True(leftBehind is null, $"An account was left behind, its holder: {Holder(leftBehind)}.");
        Assert.True(HttpStatusCode.NotFound == refused.StatusCode, $"The opening: {(int)refused.StatusCode}: {refusedBody}");
        Assert.Contains(PersonMessages.PersonNotFound, refusedBody);
        Assert.Equal(0, await AccountCountAsync(person));
        Assert.Equal(useCase == HardDeletion, await PersonAsync(person) is null);
        Assert.True(waited, "The opening never waited for the deletion.");
    }

    [FunctionalTheory]
    [InlineData(PersonRead, PersonReadJoin)]
    [InlineData(AccountInsert, null)]
    public async Task GivenAnAccountOpeningNotYetCommitted_WhenThePassSuspendsThePersonForTheirErasure_ThenItWaitsAndTheAccountGoesWithThem(
        string heldAfter, string? containing)
    {
        // Given a Scope Admin whose erasure was blocked when they asked and no longer is, and the opening of an
        // account for them on a free plan (UC-80), held once it has read them, or once it has inserted the
        // account, and not yet committed
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        await using (var context = db.CreateContext())
        {
            await context.Persons.Where(x => x.Id == person.Id).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.ErasureRequestedAt, s_longAgo)
                .SetProperty(x => x.ErasureBlockedReason, ErasureMessages.BlockedByLastScopeOwnership));
        }

        var hold = new PauseAfter(heldAfter, containing);
        using var host = StartApi(hold);
        var opening = OpenAsync(host, person, plan: "growth");
        await ReachedAsync(hold, opening);

        // When the anonymisation pass retries the request, which suspends the person and, the request being
        // older than its deadline, erases them in the same run
        await using var passContext = PostgresFixture.CreateContext(db.RuntimeConnectionString);
        var run = IdentityAnonymisationTests.Handler(passContext).HandleAsync(new AnonymiseExpiredDeletionsCommand());
        var waited = await LockWaits.WaitForLockWaiterOrDoneAsync(db, hold.Pid, run);
        hold.Resume();
        using var opened = await opening;
        var result = await run;

        // Then the account was opened, and the pass, which waited for it, took it with the person: no account is
        // left naming a person who is erased
        var openedBody = await opened.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.Created == opened.StatusCode, $"The opening: {(int)opened.StatusCode}: {openedBody}");
        var erased = (await PersonAsync(person))!;
        Assert.True(erased.IsDeleted, $"The pass did not suspend the person: {string.Join(" | ", result.Errors)}");
        Assert.True(erased.AnonymisedAt is not null, $"The pass did not erase the person: {string.Join(" | ", result.Errors)}");
        var account = await AccountAsync(OpenedId(openedBody));
        Assert.True(
            account is null,
            $"An account was left to an erased person: {account?.Status}, plan {account?.PlanId}, its holder: {Holder(account)}.");
        Assert.True(waited, "The pass never waited for the opening of the account.");
    }

    [FunctionalFact]
    public async Task GivenAnAccountOpeningNotYetCommitted_WhenAnotherIsOpenedForTheSamePerson_ThenItWaitsAndAnswersThatOneExists()
    {
        // Given a Scope Admin who holds no account, and the opening of one for them, held once it has read that
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        var hold = new PauseAfter(PersonRead, PersonReadJoin);
        using var host = StartApi(hold);
        var first = OpenAsync(host, person, plan: "growth");
        await ReachedAsync(hold, first);

        // When a second account is opened for them before the first is inserted
        var second = OpenAsync(host, person, plan: null);
        var waited = await LockWaits.WaitForLockWaiterOrDoneAsync(db, hold.Pid, second);
        hold.Resume();
        using var opened = await first;
        using var refused = await second;

        // Then the second, which waited for the first, is answered as AF-80b answers a person who holds an
        // account, and neither as the write that broke the one-account-a-person index
        var refusedBody = await refused.Content.ReadAsStringAsync();
        Assert.True(
            HttpStatusCode.Created == opened.StatusCode,
            $"The first opening: {(int)opened.StatusCode}: {await opened.Content.ReadAsStringAsync()}");
        Assert.True(HttpStatusCode.Conflict == refused.StatusCode, $"The second opening: {(int)refused.StatusCode}: {refusedBody}");
        Assert.Contains(CustomerAccountMessages.AccountAlreadyExists, refusedBody);
        Assert.Equal(1, await AccountCountAsync(person));
        Assert.True(waited, "The second opening never waited for the first.");
    }

    /// <summary>Older than any date another class seeds, so the pass takes this class's person first.</summary>
    private static readonly DateTime s_longAgo = new(1999, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static string AsSystemAdmin => TestTokens.ForRole((int)Roles.SystemAdmin);

    /// <summary>UC-80's opening of an account for <paramref name="person" />, on a free plan or with none.</summary>
    private static Task<HttpResponseMessage> OpenAsync(WebApiHost<Program> host, Person person, string? plan) =>
        SendAsync(host, HttpMethod.Post, "/api/customer-accounts", AsSystemAdmin, new { personId = person.PublicId, plan });

    /// <summary>The deletion of <paramref name="person" /> as <paramref name="useCase" /> sends it.</summary>
    private static Task<HttpResponseMessage> DeleteAsync(WebApiHost<Program> host, string useCase, Person person) =>
        useCase switch
        {
            LogicalDeletion => SendAsync(host, HttpMethod.Delete, $"/api/persons/{person.PublicId}", AsSystemAdmin),
            HardDeletion => SendAsync(host, HttpMethod.Delete, $"/api/persons/{person.PublicId}/hard", AsSystemAdmin),
            ErasureRequest => SendAsync(
                host, HttpMethod.Post, "/api/auth/erasure-request",
                TestTokens.For(person.PublicId, (int)Roles.ScopeAdmin), new { password = Seeds.Password }),
            _ => throw new ArgumentOutOfRangeException(nameof(useCase), useCase, null)
        };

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

    private static async Task ReachedAsync(PauseAfter hold, Task request)
    {
        await Task.WhenAny(hold.Reached, request).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(hold.Reached.IsCompleted, "The request ended before it reached the statement it is held after.");
    }

    /// <summary>The public id of the account an opening answered.</summary>
    private static Guid OpenedId(string body) =>
        JsonDocument.Parse(body).RootElement.GetProperty("data").GetProperty("id").GetGuid();

    private static string Holder(CustomerAccount? account) => account?.PersonId?.ToString() ?? "none";

    private async Task<Person?> PersonAsync(Person person)
    {
        await using var context = db.CreateContext();
        return await context.Persons.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(x => x.Id == person.Id);
    }

    /// <summary>The account by its public id, which it keeps when a hard deletion clears its holder.</summary>
    private async Task<CustomerAccount?> AccountAsync(Guid publicId)
    {
        await using var context = db.CreateContext();
        return await context.CustomerAccounts.AsNoTracking().SingleOrDefaultAsync(x => x.PublicId == publicId);
    }

    private async Task<int> AccountCountAsync(Person person)
    {
        await using var context = db.CreateContext();
        return await context.CustomerAccounts.CountAsync(x => x.PersonId == person.Id);
    }

    /// <summary>A host whose every request context carries <paramref name="hold" />.</summary>
    private static WebApiHost<Program> StartApi(PauseAfter hold) => WebApiHost<Program>.Start(new WebApiHostOptions
    {
        EnvironmentName = "local",
        ConfigureServices = services =>
            services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors((IInterceptor)hold))
    });
}
