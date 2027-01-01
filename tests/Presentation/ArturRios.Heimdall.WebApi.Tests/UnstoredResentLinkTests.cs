using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Domain.Email;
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
///     A verification link sent again whose token the database did not store (#405), through HTTP against the
///     real database, for the two requests that replace a person's links: their own (UC-15) and an
///     administrator's (UC-51). The links the person already holds keep working, nothing is mailed, and the
///     failure is answered.
/// </summary>
/// <remarks>
///     <para>
///         A write of the replacement is failed as <see cref="UnstoredLinkTests" /> fails a link's insert
///         (<see cref="FailingCommand" />), or its commit is (<see cref="FailingCommit" />), in a host whose
///         every context carries the fault and whose verification sender records what it is handed in place of
///         mailing it. The fault fires once, so the same request sent again meets a working database. The
///         links the person already holds are seeded, since a mailed link's token is never stored; they were
///         issued long enough ago that no cooldown counts them (AF-51e).
///     </para>
///     <para>
///         <see cref="UnstoredLinkTests" /> shows the same two requests for a person who holds no link, and
///         the requests that issue a link and retire none.
///     </para>
/// </remarks>
[Collection(nameof(FunctionalCollection))]
public class UnstoredResentLinkTests(PostgresFixture db)
{
    private const string VerificationTokens = "email_verification_token";
    private const string OwnRoute = "/api/auth/resend-verification";

    // The person asking for their own link again (UC-15). The second update is the retirement of the second
    // link, by which time the first is written.

    [FunctionalTheory]
    [InlineData("INSERT", 1, true, HttpStatusCode.ServiceUnavailable, RelationalErrors.TransientMessage)]
    [InlineData("INSERT", 1, false, HttpStatusCode.BadRequest, RelationalErrors.GenericMessage)]
    [InlineData("UPDATE", 2, true, HttpStatusCode.ServiceUnavailable, RelationalErrors.TransientMessage)]
    public async Task GivenAWriteOfTheReplacementFails_WhenAPersonAsksForTheirLinkAgain_ThenTheFailureIsAnsweredNothingIsMailedAndTheLinksHeldStillVerify(
        string verb, int occurrence, bool transient, HttpStatusCode status, string error)
    {
        // Given a person holding two live links
        var person = await Seeds.PersonAsync(
            db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = "resent-own", EmailVerified = false });
        var first = await SeedLinkAsync(person);
        var second = await SeedLinkAsync(person);
        var fault = new FailingCommand(verb, VerificationTokens, occurrence, transient);
        using var api = StartApi(fault);
        api.Host.Authorize(TestTokens.For(person.PublicId, (int)Roles.SystemAdmin));

        // When (UC-15)
        using var failed = await api.Host.Client.PostAsync(OwnRoute, null);

        // Then
        Assert.True(fault.Fired);
        await AssertFailedWithAsync(failed, status, error, api.Mailed(person.Email), await LinksAsync(person), first, second);

        // And the send stays charged to the person's budget, as any send reserved and then not made does
        // (FR-PE-16): asked again inside the cooldown, it is refused, and still nothing is retired or mailed
        using var retry = await api.Host.Client.PostAsync(OwnRoute, null);
        Assert.Equal(HttpStatusCode.TooManyRequests, retry.StatusCode);
        Assert.Empty(api.Mailed(person.Email));
        AssertHeld(await LinksAsync(person), first, second);

        // And during that cooldown a link held still verifies the address (UC-14)
        await AssertVerifiesAsync(api, person, first);
    }

    // An administrator asking on the person's behalf (UC-51).

    [FunctionalTheory]
    [InlineData("INSERT", 1, true, HttpStatusCode.ServiceUnavailable, RelationalErrors.TransientMessage)]
    [InlineData("INSERT", 1, false, HttpStatusCode.BadRequest, RelationalErrors.GenericMessage)]
    [InlineData("UPDATE", 2, true, HttpStatusCode.ServiceUnavailable, RelationalErrors.TransientMessage)]
    public async Task GivenAWriteOfTheReplacementFails_WhenAnAdminSendsAVerificationEmail_ThenTheFailureIsAnsweredNothingIsMailedAndTheLinksHeldStillVerify(
        string verb, int occurrence, bool transient, HttpStatusCode status, string error)
    {
        // Given a person holding two live links
        var target = await Seeds.PersonAsync(
            db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = "resent-admin", EmailVerified = false });
        var first = await SeedLinkAsync(target);
        var second = await SeedLinkAsync(target);
        var fault = new FailingCommand(verb, VerificationTokens, occurrence, transient);
        using var api = StartApi(fault);
        api.Host.Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When (UC-51)
        using var failed = await api.Host.Client.PostAsync(AdminRoute(target), null);

        // Then
        Assert.True(fault.Fired);
        await AssertFailedWithAsync(failed, status, error, api.Mailed(target.Email), await LinksAsync(target), first, second);

        // And a link held still verifies the address (UC-14)
        await AssertVerifiesAsync(api, target, first);
    }

    // The same request sent again meets a working database: one link is mailed, and it replaces the ones held.

    [FunctionalTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenAReplacementThatCouldNotBeStored_WhenTheLinkIsAskedForAgain_ThenOneLinkIsMailedAndOnlyItVerifies(
        bool byAnAdmin)
    {
        // Given a replacement that failed, which left the link held as the live one
        var person = await Seeds.PersonAsync(
            db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = "resent-retry", EmailVerified = false });
        var held = await SeedLinkAsync(person);
        var fault = new FailingCommand("INSERT", VerificationTokens, transient: true);
        using var api = StartApi(fault);
        api.Host.Authorize(byAnAdmin
            ? TestTokens.ForRole((int)Roles.SystemAdmin)
            : TestTokens.For(person.PublicId, (int)Roles.SystemAdmin));
        var route = byAnAdmin ? AdminRoute(person) : OwnRoute;
        using var failed = await api.Host.Client.PostAsync(route, null);
        Assert.True(fault.Fired);
        AssertHeld(await LinksAsync(person), held);

        // When it is sent again: at once by the administrator, whose cooldown counts the links issued and none
        // was (AF-51e); by the person once the cooldown their failed send started has run out (AF-15b)
        if (!byAnAdmin)
        {
            await EndTheAccountEmailCooldownAsync(person);
        }

        using var retry = await api.Host.Client.PostAsync(route, null);

        // Then one link is mailed, and it replaces the one held
        var answer = await retry.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.OK == retry.StatusCode, $"{(int)retry.StatusCode}: {answer}");
        var mail = Assert.Single(api.Mailed(person.Email));
        var links = await LinksAsync(person);
        Assert.Equal(2, links.Count);
        Assert.True(links.Single(link => link.TokenHash == SingleUseTokenHash.Of(held)).Used);
        Assert.False(links.Single(link => link.TokenHash == SingleUseTokenHash.Of(mail.Token)).Used);

        // And only the new one verifies
        using var old = await VerifyAsync(api, held);
        Assert.Equal(HttpStatusCode.BadRequest, old.StatusCode);
        Assert.Contains(AuthMessages.TokenAlreadyUsed, await old.Content.ReadAsStringAsync());
        await AssertVerifiesAsync(api, person, mail.Token);
    }

    // The commit is the last thing that can fail: until it has gone through nothing is mailed, and the database
    // rolls the retirement back with the insert.

    [FunctionalTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenTheCommitOfTheReplacementFails_WhenTheLinkIsAskedForAgain_ThenNothingIsMailedAndTheLinksHeldStillVerify(
        bool byAnAdmin)
    {
        // Given a person holding two live links, and the commit of the transaction that stores a new one failing
        var person = await Seeds.PersonAsync(
            db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = "resent-commit", EmailVerified = false });
        var first = await SeedLinkAsync(person);
        var second = await SeedLinkAsync(person);
        var fault = new FailingCommit("INSERT", VerificationTokens);
        using var api = StartApi(fault);
        api.Host.Authorize(byAnAdmin
            ? TestTokens.ForRole((int)Roles.SystemAdmin)
            : TestTokens.For(person.PublicId, (int)Roles.SystemAdmin));

        // When (UC-51, UC-15)
        using var failed = await api.Host.Client.PostAsync(byAnAdmin ? AdminRoute(person) : OwnRoute, null);

        // Then the request is not answered as sent, nothing was mailed, and the links held are the live ones
        var answer = await failed.Content.ReadAsStringAsync();
        Assert.True(fault.Fired, $"No transaction held the insert of the new link. Answered {(int)failed.StatusCode}: {answer}");
        Assert.False(failed.IsSuccessStatusCode, $"{(int)failed.StatusCode}: {answer}");
        Assert.Empty(api.Mailed(person.Email));
        AssertHeld(await LinksAsync(person), first, second);

        // And a link held still verifies the address (UC-14)
        await AssertVerifiesAsync(api, person, first);
    }

    private static string AdminRoute(Person person) => $"/api/persons/{person.PublicId}/verification-email";

    private static Task<HttpResponseMessage> VerifyAsync(Api api, string token) =>
        api.Host.Client.PostAsJsonAsync("/api/auth/verify-email", new { token });

    /// <summary>The link verifies the person's address through HTTP (UC-14), and the row says so.</summary>
    private async Task AssertVerifiesAsync(Api api, Person person, string token)
    {
        using var verification = await VerifyAsync(api, token);
        var body = await verification.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.OK == verification.StatusCode, $"{(int)verification.StatusCode}: {body}");

        await using var context = db.CreateContext();
        Assert.True(await context.Persons.Where(x => x.Id == person.Id).Select(x => x.EmailVerified).SingleAsync());
    }

    /// <summary>
    ///     The envelope a handler answers a failed write with, no mail, and the links held left as they were. One
    ///     assertion over the three, so a failure says what the request did in full.
    /// </summary>
    private static async Task AssertFailedWithAsync(
        HttpResponseMessage response, HttpStatusCode status, string error, IReadOnlyList<Mail> mailed,
        IReadOnlyList<EmailVerificationToken> links, params string[] held)
    {
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(
            status == response.StatusCode && mailed.Count == 0 && AreHeld(links, held),
            $"Answered {(int)response.StatusCode} {body}; mailed {mailed.Count} link(s); {Describe(links, held)}.");

        var envelope = JsonDocument.Parse(body).RootElement;
        Assert.Equal(JsonValueKind.Null, envelope.GetProperty("data").ValueKind);
        Assert.Equal([error], envelope.GetProperty("errors").EnumerateArray().Select(x => x.GetString()));
        Assert.False(envelope.GetProperty("success").GetBoolean());
    }

    private static void AssertHeld(IReadOnlyList<EmailVerificationToken> links, params string[] held) =>
        Assert.True(AreHeld(links, held), Describe(links, held));

    /// <summary>Whether the person's links are exactly the ones they held, every one still live.</summary>
    private static bool AreHeld(IReadOnlyList<EmailVerificationToken> links, string[] held) =>
        links.Count == held.Length &&
        held.All(token => links.Any(link => link.TokenHash == SingleUseTokenHash.Of(token) && !link.Used));

    /// <summary>What became of the links, without a token: which of those held are retired, and how many rows there are.</summary>
    private static string Describe(IReadOnlyList<EmailVerificationToken> links, string[] held)
    {
        var retired = held
            .Select((token, index) => (Index: index + 1, Hash: SingleUseTokenHash.Of(token)))
            .Where(link => links.Any(stored => stored.TokenHash == link.Hash && stored.Used))
            .Select(link => link.Index)
            .ToList();

        return $"{links.Count} link row(s) stored for {held.Length} held; " +
               (retired.Count == 0 ? "none of those held retired" : $"retired of those held: {string.Join(", ", retired)}");
    }

    /// <summary>
    ///     A live link of the person's, as one mailed hours ago left it: its token, of which the row keeps the
    ///     digest. Issued long before any cooldown's window (AF-51e reads the issue time off the expiry).
    /// </summary>
    private async Task<string> SeedLinkAsync(Person person)
    {
        var token = SingleUseToken.New();

        await using var context = db.CreateContext();
        context.EmailVerificationTokens.Add(new EmailVerificationToken
        {
            PersonId = person.Id,
            TokenHash = SingleUseTokenHash.Of(token),
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        });
        await context.SaveChangesAsync();

        return token;
    }

    private async Task<List<EmailVerificationToken>> LinksAsync(Person person)
    {
        await using var context = db.CreateContext();

        return await context.EmailVerificationTokens.AsNoTracking()
            .Where(link => link.PersonId == person.Id)
            .OrderBy(link => link.Id)
            .ToListAsync();
    }

    /// <summary>Moves the person's last account email back a day, as the cooldown running out does (FR-PE-16).</summary>
    private async Task EndTheAccountEmailCooldownAsync(Person person)
    {
        await using var context = db.CreateContext();

        await context.Persons
            .Where(x => x.Id == person.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.AccountEmailLastSentAt, DateTime.UtcNow.AddDays(-1)));
    }

    private sealed record Mail(string Email, string Token);

    /// <summary>Stands where the verification sender does, and keeps what it was asked to mail.</summary>
    private sealed class RecordingLinkSender : IEmailVerificationSender
    {
        public ConcurrentQueue<Mail> Sent { get; } = new();

        public Task SendAsync(string email, string token, string? linkBase, EmailSender? sender)
        {
            Sent.Enqueue(new Mail(email, token));
            return Task.CompletedTask;
        }
    }

    /// <summary>A host whose every context carries <paramref name="fault" /> and whose verification links go to a recorder.</summary>
    private static Api StartApi(IInterceptor fault)
    {
        var links = new RecordingLinkSender();
        var host = WebApiHost<Program>.Start(new WebApiHostOptions
        {
            EnvironmentName = "local",
            ConfigureServices = services =>
            {
                services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(fault));
                services.AddSingleton<IEmailVerificationSender>(links);
            }
        });

        return new Api(host, links);
    }

    private sealed record Api(WebApiHost<Program> Host, RecordingLinkSender Links) : IDisposable
    {
        public IReadOnlyList<Mail> Mailed(string email) =>
            [.. Links.Sent.Where(mail => string.Equals(mail.Email, email, StringComparison.OrdinalIgnoreCase))];

        public void Dispose() => Host.Dispose();
    }
}
