using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Domain.Email;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.WebApi.Documentation;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Hashing;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using ArturRios.Util.WebApi.Middleware;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     A two-factor email code the database did not store (#403), through HTTP against the real database, for
///     each of the three requests that issue one: the code is never mailed, the code the person already holds
///     keeps working, and the failure is answered where the caller is owed an answer and logged where they are
///     not.
/// </summary>
/// <remarks>
///     <para>
///         A write of the issuer is failed as <see cref="UnstoredLinkTests" /> fails a link's
///         (<see cref="FailingCommand" />), in a host whose every context carries the fault and whose code
///         sender records what it is handed in place of mailing it. The fault fires once, so the same request
///         sent again meets a working database. The code the person already holds is seeded, since a mailed
///         code's plaintext is never stored.
///     </para>
///     <para>
///         The anonymous reissue (UC-46) answers every request alike (FR-2F-16), so its log line is the only
///         trace, and it names neither the address, the code nor the challenge (NFR-22). A sign-in (UC-11) and
///         a setup (UC-36) answer the failure as any failed write is answered.
///     </para>
///     <para>
///         What a sign-in answers for it is what the catalogue of error responses must list for the sign-in, which
///         the OpenAPI document is written from (#424): the <c>503</c> of a write the database may take later, and
///         the <c>409</c> of one it refuses, shown with the real overlap, a configuration deleted under a sign-in
///         held by <see cref="PauseAfter" />.
///     </para>
/// </remarks>
[Collection(nameof(FunctionalCollection))]
public class UnstoredTwoFactorCodeTests(PostgresFixture db)
{
    private const string Codes = "two_factor_email_code";
    private const string FirstCode = "135790";

    // The sign-in's operation id, as the catalogue of error responses and the OpenAPI document name it.
    private const string SignIn = "Auth_Login";

    // The reissue is anonymous and answers every request alike (UC-46, FR-2F-16): the failure is logged.

    [FunctionalTheory]
    [InlineData("INSERT", true, RelationalErrors.TransientMessage)]
    [InlineData("INSERT", false, RelationalErrors.GenericMessage)]
    [InlineData("UPDATE", true, RelationalErrors.TransientMessage)]
    public async Task GivenAWriteOfTheReissueFails_WhenAChallengeCodeIsAskedForAgain_ThenTheAnswerIsTheSameNothingIsMailedItIsLoggedAndTheCodeHeldStillSignsIn(
        string verb, bool transient, string error)
    {
        // Given a person at their second factor, holding the code their sign-in mailed
        var person = await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = "unstored-reissue" });
        await SeedTwoFactorAsync(person, active: true);
        var challengeToken = TestTokens.ForMfaPending(person.PublicId, (int)Roles.SystemAdmin);
        var fault = new FailingCommand(verb, Codes, transient: transient);
        using var api = StartApi(fault);
        using var unknown = await ResendAsync(api, "not-a-challenge-token");
        Assert.False(fault.Fired);

        // When (UC-46)
        using var failed = await ResendAsync(api, challengeToken);

        // Then the answer is the one every request gets
        Assert.True(fault.Fired);
        Assert.Equal(HttpStatusCode.OK, failed.StatusCode);
        Assert.Equal(await AnswerAsync(unknown), await AnswerAsync(failed));

        // And nothing was mailed, the reissue stays charged to the challenge (FR-2F-13), and the code held is
        // still the one live code
        Assert.Empty(api.Mailed(person.Email));
        Assert.Equal(1, (await ConfigurationAsync(person)).EmailCodeReissueCount);
        Assert.False(Assert.Single(await CodesAsync(person)).Used);

        // And the failure is logged once, without the address, the code or the challenge (NFR-22)
        var line = Assert.Single(api.Reissue.Entries, IsTheFailure);
        Assert.Contains(error, line.Message);
        Assert.DoesNotContain("@", line.Message);
        Assert.DoesNotContain(FirstCode, line.Message);
        Assert.DoesNotContain(challengeToken, line.Message);
        Assert.DoesNotContain(
            api.Reissue.Entries, entry => entry.Message.Contains(person.Email, StringComparison.OrdinalIgnoreCase));
        Assert.Empty(api.Unhandled.Entries);

        // And the code held completes the sign-in (UC-38)
        using var verification = await VerifyAsync(api, challengeToken, FirstCode);
        var body = await verification.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.OK == verification.StatusCode, $"{(int)verification.StatusCode}: {body}");
        Assert.False(string.IsNullOrEmpty(Data(body).GetProperty("token").GetString()));
    }

    [FunctionalFact]
    public async Task GivenAReissueThatCouldNotBeStored_WhenTheCodeIsAskedForAgain_ThenANewCodeIsMailedAndOnlyItSignsIn()
    {
        // Given a reissue that failed, which left the code held as the live one
        var person = await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = "unstored-reissue-retry" });
        await SeedTwoFactorAsync(person, active: true);
        var challengeToken = TestTokens.ForMfaPending(person.PublicId, (int)Roles.SystemAdmin);
        var fault = new FailingCommand("INSERT", Codes, transient: true);
        using var api = StartApi(fault);
        using var failed = await ResendAsync(api, challengeToken);
        Assert.True(fault.Fired);
        var held = Assert.Single(await CodesAsync(person));
        Assert.False(held.Used);

        // When (UC-46), the challenge having reissues left
        using var retry = await ResendAsync(api, challengeToken);

        // Then one code is mailed, and it replaces the one held
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        var mail = Assert.Single(api.Mailed(person.Email));
        var codes = await CodesAsync(person);
        Assert.Equal(2, codes.Count);
        Assert.True(codes.Single(code => code.Id == held.Id).Used);
        Assert.Single(codes, code => !code.Used);
        Assert.Equal(2, (await ConfigurationAsync(person)).EmailCodeReissueCount);

        // And only the new one signs in
        using var old = await VerifyAsync(api, challengeToken, FirstCode);
        Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);
        using var verification = await VerifyAsync(api, challengeToken, mail.Code);
        Assert.Equal(HttpStatusCode.OK, verification.StatusCode);
    }

    // A sign-in is answered (UC-11, AF-11g): no challenge is returned for a code that does not exist.

    [FunctionalFact]
    public async Task GivenTheCodesInsertFails_WhenAPersonWithTheEmailMethodSignsIn_ThenItAnswers503NothingIsMailedAndARetryGoesThrough()
    {
        // Given
        var person = await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = "unstored-sign-in" });
        await SeedTwoFactorAsync(person, active: true, withCode: false);
        var fault = new FailingCommand("INSERT", Codes, transient: true);
        using var api = StartApi(fault);

        // When (UC-11)
        using var failed = await LoginAsync(api, person);

        // Then
        Assert.True(fault.Fired);
        await AssertFailedWithAsync(failed, api.Mailed(person.Email));
        Assert.Empty(await CodesAsync(person));
        Assert.Empty(api.Unhandled.Entries);

        // And it is an answer the catalogue of error responses lists for the sign-in, by the write's own
        // message and not only as a failure thrown to the pipeline (#424)
        AssertCatalogued(SignIn, HttpStatusCode.ServiceUnavailable, nameof(RelationalErrors.TransientMessage));

        // And sent again, it goes through: the challenge's code is the one mailed
        using var retry = await LoginAsync(api, person);
        var body = await retry.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.OK == retry.StatusCode, $"{(int)retry.StatusCode}: {body}");
        var mail = Assert.Single(api.Mailed(person.Email));
        using var verification = await VerifyAsync(api, Data(body).GetProperty("challengeToken").GetString()!, mail.Code);
        Assert.Equal(HttpStatusCode.OK, verification.StatusCode);
    }

    // The configuration can go between a sign-in's read of it and the insert of its code: the person turns
    // two-factor off from another session (UC-39), which deletes it. The challenge's start and the lock then find
    // no row and say nothing, and the insert breaks the code's foreign key: the repository's integrity
    // violation, which the sign-in returns as it returns any error of that write (#424).

    [FunctionalFact]
    public async Task GivenTheConfigurationIsDeletedWhileAPersonSignsIn_WhenTheCodeCannotBeStored_ThenItAnswers409NothingIsMailedAndTheCatalogueListsIt()
    {
        // Given a sign-in held just after it started its challenge: no transaction is open, so it holds no lock
        var person = await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = "configuration-gone" });
        await SeedTwoFactorAsync(person, active: true, withCode: false);
        var held = new PauseAfter("UPDATE", containing: "two_factor_auth");
        using var api = StartApi(held);

        var signIn = LoginAsync(api, person);
        await held.Reached.WaitAsync(TimeSpan.FromSeconds(30));

        // When the configuration is deleted, as UC-39 deletes it, and the sign-in goes on (UC-11, AF-11g)
        await using (var context = db.CreateContext())
        {
            Assert.Equal(1, await context.TwoFactorAuths.Where(x => x.PersonId == person.Id).ExecuteDeleteAsync());
        }

        held.Resume();
        using var answered = await signIn;

        // Then
        var body = await answered.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.Conflict == answered.StatusCode, $"Answered {(int)answered.StatusCode} {body}");

        var envelope = JsonDocument.Parse(body).RootElement;
        Assert.Equal(JsonValueKind.Null, envelope.GetProperty("data").ValueKind);
        Assert.Equal(
            [RelationalErrors.IntegrityViolationMessage],
            envelope.GetProperty("errors").EnumerateArray().Select(x => x.GetString()));
        Assert.Empty(api.Mailed(person.Email));
        Assert.Empty(api.Unhandled.Entries);

        // And it is an answer the catalogue of error responses lists for the sign-in
        AssertCatalogued(SignIn, HttpStatusCode.Conflict, nameof(RelationalErrors.IntegrityViolationMessage));
    }

    // A setup is the person's own, authenticated request (UC-36): it is answered, and the code a setup initiated
    // before had mailed still confirms, since nothing replaced it.

    [FunctionalFact]
    public async Task GivenTheCodesInsertFails_WhenAPendingEmailSetupIsInitiatedAgain_ThenItAnswers503NothingIsMailedAndTheCodeHeldStillConfirms()
    {
        // Given a person with a pending email setup, holding the code it mailed
        var person = await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = "unstored-setup" });
        await SeedTwoFactorAsync(person, active: false);
        var fault = new FailingCommand("INSERT", Codes, transient: true);
        using var api = StartApi(fault);
        api.Host.Authorize(TestTokens.For(person.PublicId, (int)Roles.SystemAdmin));

        // When (UC-36, AF-36d)
        using var failed = await EnableAsync(api);

        // Then
        Assert.True(fault.Fired);
        await AssertFailedWithAsync(failed, api.Mailed(person.Email));
        Assert.False(Assert.Single(await CodesAsync(person)).Used);
        Assert.Empty(api.Unhandled.Entries);

        // And the send reserved for the code is given back to the person's budget, since nothing was mailed
        // (FR-PE-16, #414; SetupCodeSendReturnedTests has the retry, which goes through at once)
        await using (var context = db.CreateContext())
        {
            var budget = await context.Persons.AsNoTracking().SingleAsync(x => x.Id == person.Id);
            Assert.Equal(0, budget.AccountEmailsSent);
            Assert.Null(budget.AccountEmailLastSentAt);
        }

        // And the code held confirms the setup (UC-37)
        using var confirmation = await api.Host.Client.PostAsJsonAsync("/api/auth/2fa/confirm", new { emailCode = FirstCode });
        var body = await confirmation.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.OK == confirmation.StatusCode, $"{(int)confirmation.StatusCode}: {body}");
        Assert.True((await ConfigurationAsync(person)).IsActive);
    }


    private static Task<HttpResponseMessage> ResendAsync(Api api, string challengeToken) =>
        api.Host.Client.PostAsJsonAsync("/api/auth/2fa/challenge/resend", new { challengeToken });

    private static Task<HttpResponseMessage> VerifyAsync(Api api, string challengeToken, string code) =>
        api.Host.Client.PostAsJsonAsync("/api/auth/2fa/verify", new { challengeToken, code });

    private static Task<HttpResponseMessage> LoginAsync(Api api, Person person) =>
        api.Host.Client.PostAsJsonAsync("/api/auth/login", new { email = person.Email, password = Seeds.Password });

    private static Task<HttpResponseMessage> EnableAsync(Api api) =>
        api.Host.Client.PostAsJsonAsync(
            "/api/auth/2fa/enable", new { methods = new[] { "Email" }, currentPassword = Seeds.Password });

    /// <summary>
    ///     Everything a caller can read of a response: its status and its body, with the time it was built
    ///     blanked, which says nothing of what was asked.
    /// </summary>
    private static async Task<string> AnswerAsync(HttpResponseMessage response) =>
        Regex.Replace(
            $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}",
            "\"timestamp\":\"[^\"]*\"", "\"timestamp\":\"<when>\"", RegexOptions.IgnoreCase);

    private static JsonElement Data(string body) => JsonDocument.Parse(body).RootElement.GetProperty("data");

    /// <summary>
    ///     The envelope a handler answers a failed write the database may accept later with, and no mail. One
    ///     assertion over the two, so a failure says what the request did in full.
    /// </summary>
    private static async Task AssertFailedWithAsync(HttpResponseMessage response, IReadOnlyList<Mail> mailed)
    {
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(
            HttpStatusCode.ServiceUnavailable == response.StatusCode && mailed.Count == 0,
            $"Answered {(int)response.StatusCode} {body}; mailed {mailed.Count} code(s).");

        var envelope = JsonDocument.Parse(body).RootElement;
        Assert.Equal(JsonValueKind.Null, envelope.GetProperty("data").ValueKind);
        Assert.Equal(
            [RelationalErrors.TransientMessage], envelope.GetProperty("errors").EnumerateArray().Select(x => x.GetString()));
        Assert.False(envelope.GetProperty("success").GetBoolean());
    }

    /// <summary>
    ///     The catalogue the OpenAPI document's error responses are written from lists, for the operation, the
    ///     status just answered, and under it the repository's message that answered it.
    /// </summary>
    private static void AssertCatalogued(string operationId, HttpStatusCode status, string message)
    {
        var listed = ErrorResponseCatalog.For(operationId);

        Assert.True(
            listed.TryGetValue((int)status, out var entries) && entries.Contains($"{nameof(RelationalErrors)}.{message}"),
            $"{operationId} answered {(int)status} with {nameof(RelationalErrors)}.{message}; the catalogue lists "
            + (entries is null ? "no such status" : string.Join(", ", entries)) + " for it.");
    }

    private static bool IsTheFailure((LogLevel Level, string Message) entry) =>
        entry.Level == LogLevel.Error && entry.Message.Contains("could not be stored");

    /// <summary>
    ///     The person's two-factor configuration with the email method — active with a challenge outstanding, as
    ///     a sign-in leaves it, or pending, as a setup does — and, unless told otherwise, the one live code the
    ///     person holds, <see cref="FirstCode" />.
    /// </summary>
    private async Task SeedTwoFactorAsync(Person person, bool active, bool withCode = true)
    {
        await using var context = db.CreateContext();

        var configuration = new TwoFactorAuth
        {
            PersonId = person.Id,
            IsActive = active,
            EmailEnabled = true,
            ChallengeId = active ? TestTokens.SeededChallengeId : null
        };
        context.TwoFactorAuths.Add(configuration);
        await context.SaveChangesAsync();

        if (!withCode)
        {
            return;
        }

        context.TwoFactorEmailCodes.Add(new TwoFactorEmailCode
        {
            TwoFactorAuthId = configuration.Id,
            CodeHash = Hash.EncodeWithRandomSalt(FirstCode, out var salt, PasswordHashing.Configuration),
            Salt = salt,
            ExpiresAt = DateTime.UtcNow.AddMinutes(10)
        });
        await context.SaveChangesAsync();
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
    ///     A host whose every context carries <paramref name="fault" /> (a command that fails, or one the request
    ///     is held after), whose codes go to a recorder, and whose exception middleware and reissue handler log
    ///     into recorders: a failure a handler answers or logs never reaches the first.
    /// </summary>
    private static Api StartApi(IInterceptor fault)
    {
        var codes = new RecordingCodeSender();
        var unhandled = new RecordingLogger<ExceptionMiddleware>();
        var reissue = new RecordingLogger<ResendTwoFactorChallengeCodeCommandHandler>();
        var host = WebApiHost<Program>.Start(new WebApiHostOptions
        {
            EnvironmentName = "local",
            ConfigureServices = services =>
            {
                services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(fault));
                services.AddSingleton<ITwoFactorEmailSender>(codes);
                services.AddSingleton<ILogger<ExceptionMiddleware>>(unhandled);
                services.AddSingleton<ILogger<ResendTwoFactorChallengeCodeCommandHandler>>(reissue);
            }
        });

        return new Api(host, codes, unhandled, reissue);
    }

    private sealed record Api(
        WebApiHost<Program> Host,
        RecordingCodeSender Codes,
        RecordingLogger<ExceptionMiddleware> Unhandled,
        RecordingLogger<ResendTwoFactorChallengeCodeCommandHandler> Reissue) : IDisposable
    {
        public IReadOnlyList<Mail> Mailed(string email) =>
            [.. Codes.Sent.Where(mail => string.Equals(mail.Email, email, StringComparison.OrdinalIgnoreCase))];

        public void Dispose() => Host.Dispose();
    }
}
