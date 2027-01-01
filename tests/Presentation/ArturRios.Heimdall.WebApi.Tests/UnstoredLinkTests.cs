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
using ArturRios.Heimdall.WebApi.Email;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using ArturRios.Util.WebApi.Middleware;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     A password-reset or verification link whose token the database did not store (#394), through HTTP against
///     the real database: the link is never mailed, and the failure is answered where the caller is owed an
///     answer and logged where they are not.
/// </summary>
/// <remarks>
///     <para>
///         The insert of the token is failed as <see cref="CustomerScopeCascadeFailureTests" /> fails its write
///         (<see cref="FailingCommand" />), in a host whose every context carries the fault, the password
///         recovery worker's included, and whose two link senders record what they are handed in place of
///         mailing it. The fault fires once, so the same request sent again meets a working database.
///     </para>
///     <para>
///         An administrator's request (UC-51, UC-52) and a person's own (UC-15) are answered the failure as any
///         failed write is. A person's creation (UC-06) has stored the person by then and answers as created,
///         and the anonymous recovery (UC-12) was answered before anybody was looked up: for those the log line
///         is the only trace, and it names neither the address nor the token (NFR-22).
///     </para>
/// </remarks>
[Collection(nameof(FunctionalCollection))]
public class UnstoredLinkTests(PostgresFixture db)
{
    private const string ResetTokens = "password_reset_token";
    private const string VerificationTokens = "email_verification_token";

    // An administrator asking on a person's behalf is owed a real answer (UC-52 step 5, UC-51).

    [FunctionalTheory]
    [InlineData(true, HttpStatusCode.ServiceUnavailable, RelationalErrors.TransientMessage)]
    [InlineData(false, HttpStatusCode.BadRequest, RelationalErrors.GenericMessage)]
    public async Task GivenTheResetTokensInsertFails_WhenAnAdminSendsAPasswordReset_ThenTheFailureIsAnsweredNothingIsMailedAndARetryGoesThrough(
        bool transient, HttpStatusCode status, string error)
    {
        // Given
        var target = await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = "unstored-reset" });
        var fault = new FailingCommand("INSERT", ResetTokens, transient: transient);
        using var api = StartApi(fault);
        api.Host.Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When (UC-52)
        using var failed = await api.Host.Client.PostAsync($"/api/persons/{target.PublicId}/password-reset", null);

        // Then
        Assert.True(fault.Fired);
        await AssertFailedWithAsync(failed, status, error, api.Mailed(target.Email), await ResetTokenCountAsync(target));
        Assert.Empty(api.Unhandled.Entries);

        // And sent again, it goes through: no token was stored, so no cooldown is running (AF-52e)
        using var retry = await api.Host.Client.PostAsync($"/api/persons/{target.PublicId}/password-reset", null);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        await AssertTheOneLinkMailedIsStoredAsync(api, target, reset: true);
    }

    [FunctionalFact]
    public async Task GivenTheVerificationTokensInsertFails_WhenAnAdminSendsAVerificationEmail_ThenItAnswers503NothingIsMailedAndARetryGoesThrough()
    {
        // Given
        var target = await Seeds.PersonAsync(
            db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = "unstored-verify", EmailVerified = false });
        var fault = new FailingCommand("INSERT", VerificationTokens, transient: true);
        using var api = StartApi(fault);
        api.Host.Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When (UC-51)
        using var failed = await api.Host.Client.PostAsync($"/api/persons/{target.PublicId}/verification-email", null);

        // Then
        Assert.True(fault.Fired);
        await AssertFailedWithAsync(
            failed, HttpStatusCode.ServiceUnavailable, RelationalErrors.TransientMessage, api.Mailed(target.Email),
            await VerificationTokenCountAsync(target));
        Assert.Empty(api.Unhandled.Entries);

        // And sent again, it goes through (AF-51e reads the tokens issued, and none was)
        using var retry = await api.Host.Client.PostAsync($"/api/persons/{target.PublicId}/verification-email", null);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        await AssertTheOneLinkMailedIsStoredAsync(api, target, reset: false);
    }

    // The person asking for their own link again is authenticated, and acts on nobody else (UC-15).

    [FunctionalFact]
    public async Task GivenTheVerificationTokensInsertFails_WhenAPersonAsksForTheirLinkAgain_ThenItAnswers503AndNothingIsMailed()
    {
        // Given
        var person = await Seeds.PersonAsync(
            db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = "unstored-resend", EmailVerified = false });
        var fault = new FailingCommand("INSERT", VerificationTokens, transient: true);
        using var api = StartApi(fault);
        api.Host.Authorize(TestTokens.For(person.PublicId, (int)Roles.SystemAdmin));

        // When (UC-15)
        using var failed = await api.Host.Client.PostAsync("/api/auth/resend-verification", null);

        // Then
        Assert.True(fault.Fired);
        await AssertFailedWithAsync(
            failed, HttpStatusCode.ServiceUnavailable, RelationalErrors.TransientMessage, api.Mailed(person.Email),
            await VerificationTokenCountAsync(person));
        Assert.Empty(api.Unhandled.Entries);

        // And the send stays charged to the person's budget, as any send reserved and then not made does
        // (FR-PE-16): asked again inside the cooldown, it is refused and still nothing is mailed
        using var retry = await api.Host.Client.PostAsync("/api/auth/resend-verification", null);
        Assert.Equal(HttpStatusCode.TooManyRequests, retry.StatusCode);
        Assert.Empty(api.Mailed(person.Email));
    }

    // A person's creation has stored the person by the time their link is issued (UC-06 steps 5 and 6): it answers
    // as created, and a link that could not be stored is not mailed, as one that could not be delivered does not
    // arrive. The person asks for it again (UC-15), or an administrator does (UC-51).

    [FunctionalFact]
    public async Task GivenTheVerificationTokensInsertFails_WhenAnAdminIsCreated_ThenThePersonIsCreatedNothingIsMailedAndTheFailureIsLogged()
    {
        var email = Seeds.UniqueEmail("unstored-admin");

        await AssertCreatedWithoutALinkAsync<CreateAdminCommandHandler>(
            "/api/persons", new { name = "Unstored Admin", email, password = Seeds.Password, role = (int)Roles.ScopeAdmin },
            email);
    }

    [FunctionalFact]
    public async Task GivenTheVerificationTokensInsertFails_WhenAUserIsCreated_ThenThePersonIsCreatedNothingIsMailedAndTheFailureIsLogged()
    {
        var scope = await Seeds.ScopeAsync(db);
        var email = Seeds.UniqueEmail("unstored-user");

        await AssertCreatedWithoutALinkAsync<CreateUserCommandHandler>(
            $"/api/scopes/{scope.PublicId}/persons", new { name = "Unstored User", email, password = Seeds.Password },
            email);
    }

    [FunctionalFact]
    public async Task GivenTheVerificationTokensInsertFails_WhenAScopeOwnerIsCreated_ThenThePersonIsCreatedNothingIsMailedAndTheFailureIsLogged()
    {
        var scope = await Seeds.ScopeAsync(db);
        var email = Seeds.UniqueEmail("unstored-owner");

        await AssertCreatedWithoutALinkAsync<CreateScopeOwnerCommandHandler>(
            $"/api/scopes/{scope.PublicId}/owners", new { name = "Unstored Owner", email, password = Seeds.Password },
            email);
    }

    // The anonymous recovery is answered before anybody is looked up (UC-12, FR-PR-02), so its answer cannot
    // depend on the write: what must not happen is the mail, and the failure is the worker's to log.

    [FunctionalTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenTheResetTokensInsertFails_WhenAPasswordRecoveryIsRequested_ThenTheAnswerIsTheSameNothingIsMailedAndTheFailureIsLogged(
        bool scopeAdmin)
    {
        // Given an administrator, or a Scope Admin recovering through the scope they own (FR-PR-09)
        var scope = await Seeds.ScopeAsync(db);
        var person = scopeAdmin
            ? await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "unstored-owner", Owns = [scope] })
            : await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = "unstored-recovery" });
        var fault = new FailingCommand("INSERT", ResetTokens, transient: true);
        using var api = StartApi(fault);

        // When (UC-12)
        object body = scopeAdmin
            ? new { email = person.Email, scopeId = scope.PublicId, scopeAdmin = true }
            : new { email = person.Email };
        using var response = await api.Host.Client.PostAsJsonAsync("/api/auth/password-recovery", body);

        // Then the answer is the one every request gets
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // And once the worker has met the fault and either logged it or mailed regardless
        await Poll.UntilAsync(
            () => fault.Fired && (api.Recovery.Entries.Any(IsTheFailure) || api.Mailed(person.Email).Count > 0),
            "The password recovery worker neither logged the failed insert nor mailed anything.");

        // nothing was mailed, no token exists, and the failure is logged without the address
        AssertNothingMailed(api.Mailed(person.Email), await ResetTokenCountAsync(person));
        AssertLoggedWithoutTheAddress(api.Recovery.Entries, person.Email);
        Assert.Empty(api.RecoveryDispatch.Entries);
    }

    private async Task AssertCreatedWithoutALinkAsync<THandler>(string route, object body, string email)
    {
        // Given
        var fault = new FailingCommand("INSERT", VerificationTokens, transient: true);
        var log = new RecordingLogger<THandler>();
        using var api = StartApi(fault, services => services.AddSingleton<ILogger<THandler>>(log));
        api.Host.Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When (UC-06)
        using var response = await api.Host.Client.PostAsJsonAsync(route, body);

        // Then the person exists and the request says so
        Assert.True(fault.Fired);
        var answer = await response.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.Created == response.StatusCode, $"{(int)response.StatusCode}: {answer}");
        var person = await PersonAsync(email);
        Assert.NotNull(person);
        Assert.False(person.EmailVerified);

        // And nothing was mailed, no token exists, and the failure is logged without the address
        AssertNothingMailed(api.Mailed(email), await VerificationTokenCountAsync(person));
        AssertLoggedWithoutTheAddress(log.Entries, email);
        Assert.Empty(api.Unhandled.Entries);
    }

    /// <summary>
    ///     The envelope a handler answers a failed write with, and neither a mail nor a token. One assertion over
    ///     the three, so a failure says what the request did in full.
    /// </summary>
    private static async Task AssertFailedWithAsync(
        HttpResponseMessage response, HttpStatusCode status, string error, IReadOnlyList<Mail> mailed, int tokens)
    {
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(
            status == response.StatusCode && mailed.Count == 0 && tokens == 0,
            $"Answered {(int)response.StatusCode} {body}; mailed {Describe(mailed)}; {tokens} token row(s) stored.");

        var envelope = JsonDocument.Parse(body).RootElement;
        Assert.Equal(JsonValueKind.Null, envelope.GetProperty("data").ValueKind);
        Assert.Equal([error], envelope.GetProperty("errors").EnumerateArray().Select(x => x.GetString()));
        Assert.False(envelope.GetProperty("success").GetBoolean());
    }

    private static void AssertNothingMailed(IReadOnlyList<Mail> mailed, int tokens) =>
        Assert.True(
            mailed.Count == 0 && tokens == 0, $"Mailed {Describe(mailed)}; {tokens} token row(s) stored.");

    /// <summary>What was mailed, without the token: its length says it was a link's.</summary>
    private static string Describe(IReadOnlyList<Mail> mailed) =>
        mailed.Count == 0
            ? "nothing"
            : $"{mailed.Count} link(s), with a token of {string.Join(", ", mailed.Select(mail => mail.Token.Length))} characters";

    private static bool IsTheFailure((LogLevel Level, string Message) entry) =>
        entry.Level == LogLevel.Error && entry.Message.Contains("could not be stored");

    private static void AssertLoggedWithoutTheAddress(
        IReadOnlyCollection<(LogLevel Level, string Message)> entries, string email)
    {
        var line = Assert.Single(entries, IsTheFailure);

        Assert.Contains(RelationalErrors.TransientMessage, line.Message);
        Assert.DoesNotContain(entries, entry => entry.Message.Contains(email, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("@", line.Message);
    }

    /// <summary>The retry mailed one link, and its token is the one row stored for the person.</summary>
    private async Task AssertTheOneLinkMailedIsStoredAsync(Api api, Person person, bool reset)
    {
        var mail = Assert.Single(api.Mailed(person.Email));
        var hash = SingleUseTokenHash.Of(mail.Token);

        await using var context = db.CreateContext();

        var stored = reset
            ? await context.PasswordResetTokens.Where(x => x.PersonId == person.Id).Select(x => x.TokenHash).ToListAsync()
            : await context.EmailVerificationTokens.Where(x => x.PersonId == person.Id).Select(x => x.TokenHash).ToListAsync();

        Assert.Equal([hash], stored);
    }

    private async Task<int> ResetTokenCountAsync(Person person)
    {
        await using var context = db.CreateContext();
        return await context.PasswordResetTokens.CountAsync(x => x.PersonId == person.Id);
    }

    private async Task<int> VerificationTokenCountAsync(Person person)
    {
        await using var context = db.CreateContext();
        return await context.EmailVerificationTokens.CountAsync(x => x.PersonId == person.Id);
    }

    private async Task<Person?> PersonAsync(string email)
    {
        await using var context = db.CreateContext();
        return await context.Persons.AsNoTracking().SingleOrDefaultAsync(x => x.Email == email);
    }

    private sealed record Mail(string Email, string Token);

    /// <summary>Stands where both link senders do, and keeps what it was asked to mail.</summary>
    private sealed class RecordingLinkSender : IPasswordResetSender, IEmailVerificationSender
    {
        public ConcurrentQueue<Mail> Sent { get; } = new();

        public Task SendAsync(string email, string token, string? linkBase, EmailSender? sender)
        {
            Sent.Enqueue(new Mail(email, token));
            return Task.CompletedTask;
        }
    }

    /// <summary>
    ///     A host whose every context carries <paramref name="fault" />, whose links go to a recorder, and whose
    ///     exception middleware and password recovery worker log into recorders: a failure a handler answers
    ///     never reaches the first, and one the worker handles never reaches its dispatcher's.
    /// </summary>
    private static Api StartApi(FailingCommand fault, Action<IServiceCollection>? configure = null)
    {
        var links = new RecordingLinkSender();
        var unhandled = new RecordingLogger<ExceptionMiddleware>();
        var recovery = new RecordingLogger<PasswordRecoveryProcessor>();
        var dispatch = new RecordingLogger<PasswordRecoveryDispatcher>();
        var host = WebApiHost<Program>.Start(new WebApiHostOptions
        {
            EnvironmentName = "local",
            ConfigureServices = services =>
            {
                services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(fault));
                services.AddSingleton<IPasswordResetSender>(links);
                services.AddSingleton<IEmailVerificationSender>(links);
                services.AddSingleton<ILogger<ExceptionMiddleware>>(unhandled);
                services.AddSingleton<ILogger<PasswordRecoveryProcessor>>(recovery);
                services.AddSingleton<ILogger<PasswordRecoveryDispatcher>>(dispatch);
                configure?.Invoke(services);
            }
        });

        return new Api(host, links, unhandled, recovery, dispatch);
    }

    private sealed record Api(
        WebApiHost<Program> Host,
        RecordingLinkSender Links,
        RecordingLogger<ExceptionMiddleware> Unhandled,
        RecordingLogger<PasswordRecoveryProcessor> Recovery,
        RecordingLogger<PasswordRecoveryDispatcher> RecoveryDispatch) : IDisposable
    {
        public IReadOnlyList<Mail> Mailed(string email) =>
            [.. Links.Sent.Where(mail => string.Equals(mail.Email, email, StringComparison.OrdinalIgnoreCase))];

        public void Dispose() => Host.Dispose();
    }
}
