using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     A two-factor configuration always has a method (System Requirements §4.9, #421), through HTTP against the
///     real database: a confirmation (UC-37) refuses a pending configuration that has none with AF-37a's answer
///     and changes nothing, and a setup (UC-36) never stores one, whatever fails after it has written the
///     configuration and while it is between two of its writes.
/// </summary>
/// <remarks>
///     <para>
///         <b>What it was.</b> A first setup inserted the pending configuration with neither method and recorded
///         the methods in its last save, so a failure in between left <c>email_enabled = false</c> and
///         <c>app_enabled = false</c>, as did a setup that replaced a pending one when it failed once the method
///         dropped was cleared and before the one selected was recorded. The confirmation asks a code only of a
///         method that is enabled: with no body it answered <c>200</c>, issued ten recovery codes and activated
///         a configuration no sign-in could offer a method for.
///     </para>
///     <para>
///         <b>How the setup is failed.</b> By the switches of <see cref="SetupCodeSendReturnedTests" />, each way
///         it fails an email setup after the pending configuration is created (<see cref="FailingCommand" />,
///         <see cref="FailingCommit" />, a sender that throws). The overlap is the real one, as in
///         <see cref="LockOrderTests" />: the setup is held just after it inserts the configuration
///         (<see cref="PauseAfter" />) and the confirmation is sent meanwhile.
///     </para>
///     <para>
///         <b>The rows an earlier version left.</b> The CHANGELOG's entry gives the operator
///         <see cref="ConfigurationsWithNoMethod" /> word for word. It is written once, here, where it is run,
///         and the last test fails when the CHANGELOG's text and it differ.
///     </para>
/// </remarks>
[Collection(nameof(FunctionalCollection))]
public class NoMethodTwoFactorSetupTests(PostgresFixture db)
{
    private const string Configurations = "two_factor_auth";
    private const string Codes = "two_factor_email_code";
    private const string FirstCode = "135790";
    private static readonly TimeSpan s_bound = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     The configurations with neither method, pending and active, by the person they belong to: what an
    ///     operator runs to find those a version before #421 left. It only reads, and the API's login may run it.
    /// </summary>
    private const string ConfigurationsWithNoMethod =
        """
        SELECT p.public_id, t.is_active, t.created_at
        FROM heimdall.two_factor_auth t
        JOIN heimdall.person p ON p.id = t.person_id
        WHERE NOT t.app_enabled AND NOT t.email_enabled
        ORDER BY t.is_active DESC, t.created_at;
        """;

    // UC-37: a configuration with no method is nothing to confirm.

    [FunctionalTheory]
    [InlineData(null, null)]
    [InlineData("123456", FirstCode)]
    public async Task GivenAPendingConfigurationWithNoMethod_WhenTheSetupIsConfirmed_ThenItAnswers404AndChangesNothing(
        string? appCode, string? emailCode)
    {
        // Given a person whose pending configuration has neither method, as a failed setup used to leave it,
        // and a live email code stored against it
        var person = await SeedPersonAsync("no-method-confirm");
        await SeedPendingAsync(person, app: false, email: false, withCode: true);
        var before = await PersonAsync(person);
        using var api = StartApi();
        api.Host.Authorize(TestTokens.For(person.PublicId, (int)Roles.SystemAdmin));

        // When (UC-37), with no code and with a code for each method
        using var confirmation = await ConfirmAsync(api, appCode, emailCode);

        // Then it is answered as no setup in progress is (AF-37a)
        var body = await confirmation.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.NotFound == confirmation.StatusCode, $"{(int)confirmation.StatusCode}: {body}");
        Assert.Contains(TwoFactorMessages.NoPendingSetup, body);

        // And nothing is changed: no activation, no recovery codes, no token revoked, no re-authentication
        // charged, and the code not spent
        await AssertNothingIsActivatedAsync(person, before);
        var after = await PersonAsync(person);
        Assert.Equal(before.FailedReauthenticationAttempts, after.FailedReauthenticationAttempts);
        Assert.Equal(before.ReauthenticationWindowStartedAt, after.ReauthenticationWindowStartedAt);
        Assert.Equal([false], (await CodesAsync(person)).Select(code => code.Used));
    }

    [FunctionalFact]
    public async Task GivenAPendingConfigurationWithNoMethod_WhenTheSetupIsInitiatedAgain_ThenItsCodeConfirms()
    {
        // Given a person whose pending configuration has neither method, as a failed setup used to leave it
        var person = await SeedPersonAsync("no-method-again");
        await SeedPendingAsync(person, app: false, email: false);
        using var api = StartApi();
        api.Host.Authorize(TestTokens.For(person.PublicId, (int)Roles.SystemAdmin));

        // When the setup is initiated again (UC-36, AF-36d)
        using var setup = await EnableAsync(api, "Email");

        // Then it goes through, the configuration has its method, and the code mailed confirms it (UC-37)
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        Assert.Equal((false, false, true), await MethodsAsync(person));
        await AssertConfirmsAsync(api, person, Assert.Single(api.Mailed(person.Email)).Code);
    }

    // UC-36: a setup that fails after it has written the configuration leaves it with the methods selected.

    [FunctionalTheory]
    [InlineData("the code's insert", HttpStatusCode.ServiceUnavailable, false)]
    [InlineData("the code's commit", HttpStatusCode.ServiceUnavailable, false)]
    [InlineData("the code's commit, applied", HttpStatusCode.ServiceUnavailable, false)]
    [InlineData("the read of the scope's sender", HttpStatusCode.InternalServerError, false)]
    [InlineData("the sender", HttpStatusCode.InternalServerError, true)]
    [InlineData("the last save", HttpStatusCode.ServiceUnavailable, true)]
    public async Task GivenAFirstEmailSetupFailsAfterItsConfigurationIsCreated_WhenItIsConfirmedWithNoCode_ThenItIsRefusedAndTheConfigurationKeepsItsMethod(
        string failing, HttpStatusCode answer, bool mailed)
    {
        // Given a person at their first setup (a scope's member, whose sender is read from the scope), and one
        // step after the creation of the pending configuration failing
        var scope = await Seeds.ScopeAsync(db);
        var person = await Seeds.PersonAsync(
            db, Roles.User, new PersonOptions { EmailPrefix = "no-method-first", MemberOf = scope });
        var before = await PersonAsync(person);
        IInterceptor? fault = failing switch
        {
            "the code's insert" => new FailingCommand("INSERT", Codes, transient: true),
            "the code's commit" => new FailingCommit("INSERT", Codes),
            "the code's commit, applied" => new FailingCommit("INSERT", Codes, applied: true),
            "the read of the scope's sender" => new FailingCommand("SELECT", "scope", containing: "email_sender_address"),
            "the last save" => new FailingCommand("UPDATE", Configurations, transient: true),
            _ => null
        };
        using var api = fault is null ? StartApi() : StartApi(fault);
        api.Codes.Throws = fault is null;
        api.Host.Authorize(TestTokens.For(person.PublicId, (int)Roles.User, scope.PublicId));

        // When the setup fails (UC-36)
        using var failed = await EnableAsync(api, "Email");
        Assert.Equal(answer, failed.StatusCode);
        Assert.Equal(mailed ? 1 : 0, api.Mailed(person.Email).Count);

        // And it is confirmed with no code (UC-37)
        using var confirmation = await ConfirmAsync(api);

        // Then the confirmation is refused as a missing email code is (AF-37c), and activates nothing
        var body = await confirmation.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.Unauthorized == confirmation.StatusCode, $"{(int)confirmation.StatusCode}: {body}");
        Assert.Contains(AuthMessages.PasswordOrCodeIncorrect, body);
        await AssertNothingIsActivatedAsync(person, before);

        // And the pending configuration has the method selected: it never had none (§4.9)
        Assert.Equal((false, false, true), await MethodsAsync(person));

        // And a code that was mailed confirms it
        if (mailed)
        {
            await AssertConfirmsAsync(api, person, Assert.Single(api.Mailed(person.Email)).Code);
        }
    }

    [FunctionalFact]
    public async Task GivenAFirstAppSetupsLastSaveFails_WhenItIsConfirmedWithNoCode_ThenItIsRefusedAndTheConfigurationKeepsItsMethod()
    {
        // Given a person at their first setup, with the authenticator app alone, and the save that follows the
        // creation of the pending configuration failing
        var person = await SeedPersonAsync("no-method-app");
        var before = await PersonAsync(person);
        var fault = new FailingCommand("UPDATE", Configurations, transient: true);
        using var api = StartApi(fault);
        api.Host.Authorize(TestTokens.For(person.PublicId, (int)Roles.SystemAdmin));

        // When the setup fails (UC-36), and it is confirmed with no code (UC-37)
        using var failed = await EnableAsync(api, "App");
        Assert.True(fault.Fired);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        using var confirmation = await ConfirmAsync(api);

        // Then the confirmation is refused as a missing app code is (AF-37b), and activates nothing
        var body = await confirmation.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.Unauthorized == confirmation.StatusCode, $"{(int)confirmation.StatusCode}: {body}");
        await AssertNothingIsActivatedAsync(person, before);

        // And the pending configuration has the method selected, and its secret (§4.9)
        Assert.Equal((false, true, false), await MethodsAsync(person));
        Assert.NotNull((await ConfigurationAsync(person)).TotpSecretEncrypted);
    }

    [FunctionalTheory]
    [InlineData("the sender")]
    [InlineData("the last save")]
    public async Task GivenAPendingAppSetupIsReplacedByAnEmailOneThatFailsOnceItsCodeIsStored_WhenItIsConfirmedWithNoCode_ThenItIsRefusedAndTheConfigurationHasTheEmailMethod(
        string failing)
    {
        // Given a person with a pending setup of the authenticator app, and the setup that replaces it with the
        // email method (AF-36d) failing once its code is stored: the app method is cleared by then
        var person = await SeedPersonAsync("no-method-replace");
        await SeedPendingAsync(person, app: true, email: false);
        var before = await PersonAsync(person);
        var fault = failing == "the last save" ? LastSaveFailing() : null;
        using var api = fault is null ? StartApi() : StartApi(fault);
        api.Codes.Throws = fault is null;
        api.Host.Authorize(TestTokens.For(person.PublicId, (int)Roles.SystemAdmin));

        // When the setup fails (UC-36), and it is confirmed with no code (UC-37)
        using var failed = await EnableAsync(api, "Email");
        Assert.False(failed.IsSuccessStatusCode);
        Assert.True(fault?.Fired ?? true, "The configuration's last save was not reached.");
        var mail = Assert.Single(api.Mailed(person.Email));
        using var confirmation = await ConfirmAsync(api);

        // Then the confirmation is refused as a missing email code is (AF-37c), and activates nothing
        var body = await confirmation.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.Unauthorized == confirmation.StatusCode, $"{(int)confirmation.StatusCode}: {body}");
        await AssertNothingIsActivatedAsync(person, before);

        // And the configuration has the method selected, stored with the code, and the code mailed confirms it
        Assert.Equal((false, false, true), await MethodsAsync(person));
        await AssertConfirmsAsync(api, person, mail.Code);
    }

    [FunctionalFact]
    public async Task GivenAPendingEmailSetupIsReplacedByAnAppOneWhoseLastSaveFails_WhenItIsConfirmedWithNoCode_ThenItIsRefusedAndTheConfigurationHasTheAppMethod()
    {
        // Given a person with a pending setup of the email method whose code they hold, and the save that ends
        // the setup replacing it with the authenticator app (AF-36d) failing: the code is retired by then, in a
        // write that used to record the email method cleared and no other in its place
        var person = await SeedPersonAsync("no-method-retire");
        await SeedPendingAsync(person, app: false, email: true, withCode: true);
        var before = await PersonAsync(person);
        var fault = LastSaveFailing();
        using var api = StartApi(fault);
        api.Host.Authorize(TestTokens.For(person.PublicId, (int)Roles.SystemAdmin));

        // When the setup fails (UC-36), and it is confirmed with no code (UC-37)
        using var failed = await EnableAsync(api, "App");
        Assert.True(fault.Fired, "The configuration's last save was not reached.");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.Equal([true], (await CodesAsync(person)).Select(code => code.Used));
        using var confirmation = await ConfirmAsync(api);

        // Then the confirmation is refused as a missing app code is (AF-37b), and activates nothing
        var body = await confirmation.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.Unauthorized == confirmation.StatusCode, $"{(int)confirmation.StatusCode}: {body}");
        await AssertNothingIsActivatedAsync(person, before);

        // And the configuration has the method selected, stored with the retirement of the code
        Assert.Equal((false, true, false), await MethodsAsync(person));
    }

    [FunctionalFact]
    public async Task GivenAPendingEmailSetupIsReplacedByAnAppOneThatIsEndedBeforeItSavesAnything_WhenItIsConfirmedWithNoCode_ThenItIsRefusedAndTheConfigurationHasAMethod()
    {
        // Given a person with a pending setup of the email method whose code they hold, and the read of the
        // codes to retire failing in the setup that replaces it with the authenticator app (AF-36d). The setup
        // is ended there, having saved nothing itself; the audit entry of the failed request is saved by the same
        // unit of work, with whatever the setup had changed on the row by then, which used to be the email
        // method cleared and no other in its place
        var person = await SeedPersonAsync("no-method-thrown");
        await SeedPendingAsync(person, app: false, email: true, withCode: true);
        var before = await PersonAsync(person);
        var fault = new FailingCommand("SELECT", Codes, containing: "two_factor_auth_id");
        using var api = StartApi(fault);
        api.Host.Authorize(TestTokens.For(person.PublicId, (int)Roles.SystemAdmin));

        // When the setup fails (UC-36), and it is confirmed with no code (UC-37)
        using var failed = await EnableAsync(api, "App");
        Assert.True(fault.Fired, "The read of the codes to retire was not reached.");
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal([false], (await CodesAsync(person)).Select(code => code.Used));
        using var confirmation = await ConfirmAsync(api);

        // Then the confirmation is refused for the code it lacks (AF-37b, AF-37c), and activates nothing
        var body = await confirmation.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.Unauthorized == confirmation.StatusCode, $"{(int)confirmation.StatusCode}: {body}");
        await AssertNothingIsActivatedAsync(person, before);

        // And the configuration has a method, whichever of its two selections was stored (§4.9)
        var (_, app, email) = await MethodsAsync(person);
        Assert.True(app || email, "The pending configuration was left with neither method.");
    }

    // The overlap: no failure at all.

    [FunctionalFact]
    public async Task GivenAFirstEmailSetupHasJustCreatedItsConfiguration_WhenItIsConfirmedWithNoCodeMeanwhile_ThenItIsRefusedAndTheSetupsCodeConfirms()
    {
        // Given a person's first setup held just after it has inserted the pending configuration, which is
        // committed, and before it stores and mails the code
        var person = await SeedPersonAsync("no-method-overlap");
        var before = await PersonAsync(person);
        var hold = new PauseAfter($"INSERT INTO heimdall.{Configurations}");
        using var api = StartApi(hold);
        api.Host.Authorize(TestTokens.For(person.PublicId, (int)Roles.SystemAdmin));
        var setup = EnableAsync(api, "Email");

        try
        {
            await Task.WhenAny(hold.Reached, setup).WaitAsync(s_bound);
            Assert.True(hold.Reached.IsCompleted, "The setup ended before it created its configuration.");

            // When the same person confirms with no code meanwhile (UC-37)
            using var confirmation = await ConfirmAsync(api);

            // Then the confirmation is refused as a missing email code is (AF-37c), and activates nothing: the
            // configuration was inserted with the method selected
            var body = await confirmation.Content.ReadAsStringAsync();
            Assert.True(
                HttpStatusCode.Unauthorized == confirmation.StatusCode, $"{(int)confirmation.StatusCode}: {body}");
            await AssertNothingIsActivatedAsync(person, before);
            Assert.Equal((false, false, true), await MethodsAsync(person));
        }
        finally
        {
            hold.Resume();
        }

        // And the setup goes on and through, and the code it mails confirms it
        using var initiated = await setup.WaitAsync(s_bound);
        Assert.Equal(HttpStatusCode.OK, initiated.StatusCode);
        await AssertConfirmsAsync(api, person, Assert.Single(api.Mailed(person.Email)).Code);
    }

    /// <summary>
    ///     Fails the save that ends a setup. It writes the configuration's whole row, <c>is_active</c> included,
    ///     which tells it from an earlier save of the row made with a code's: that one writes only the columns
    ///     the setup changed.
    /// </summary>
    private static FailingCommand LastSaveFailing() =>
        new("UPDATE", Configurations, transient: true, containing: "is_active");

    // The rows a version before #421 left.

    [FunctionalFact]
    public async Task GivenConfigurationsWithAndWithoutAMethod_WhenTheOperatorsQueryIsRunAsTheApisLogin_ThenItListsThoseWithNone()
    {
        // Given a pending and an active configuration with neither method, and one of each with a method
        var pending = await SeedPersonAsync("no-method-listed");
        var active = await SeedPersonAsync("no-method-listed");
        var pendingWithEmail = await SeedPersonAsync("no-method-listed");
        var activeWithApp = await SeedPersonAsync("no-method-listed");
        await SeedAsync(pending, active: false, app: false, email: false);
        await SeedAsync(active, active: true, app: false, email: false);
        await SeedAsync(pendingWithEmail, active: false, app: false, email: true);
        await SeedAsync(activeWithApp, active: true, app: true, email: false);

        // When the API's own login runs the query
        var found = new List<(Guid Person, bool Active)>();

        await using (var connection = new NpgsqlConnection(db.RuntimeConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(ConfigurationsWithNoMethod, connection);
            await using var reader = await command.ExecuteReaderAsync();

            while (await reader.ReadAsync())
            {
                found.Add((reader.GetGuid(0), reader.GetBoolean(1)));
            }
        }

        // Then it lists the two with no method, active first, and neither of the others
        Assert.Contains((pending.PublicId, false), found);
        Assert.Contains((active.PublicId, true), found);
        Assert.DoesNotContain(found, row => row.Person == pendingWithEmail.PublicId || row.Person == activeWithApp.PublicId);
        Assert.Equal(found.OrderByDescending(row => row.Active).Select(row => row.Active), found.Select(row => row.Active));
    }

    [FunctionalFact]
    public void GivenTheChangelog_WhenRead_ThenItQuotesTheQueryTheseTestsRun()
    {
        // Given the entry an operator reads
        var changelog = File.ReadAllText(Repository.PathTo("CHANGELOG.md")).ReplaceLineEndings("\n");

        // When, Then the query is there word for word, indented as the entry's code block is, so what the
        // operator runs is what was tested
        var quoted = string.Join(
            "\n", ConfigurationsWithNoMethod.ReplaceLineEndings("\n").Split('\n').Select(line => $"  {line}"));
        Assert.Contains(quoted, changelog);
    }

    private static Task<HttpResponseMessage> EnableAsync(Api api, params string[] methods) =>
        api.Host.Client.PostAsJsonAsync("/api/auth/2fa/enable", new { methods, currentPassword = Seeds.Password });

    private static Task<HttpResponseMessage> ConfirmAsync(Api api, string? appCode = null, string? emailCode = null) =>
        api.Host.Client.PostAsJsonAsync("/api/auth/2fa/confirm", new { appCode, emailCode });

    /// <summary>The confirmation with the code mailed goes through (UC-37), and the configuration it activates has the email method.</summary>
    private async Task AssertConfirmsAsync(Api api, Person person, string code)
    {
        using var confirmation = await ConfirmAsync(api, emailCode: code);
        var body = await confirmation.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.OK == confirmation.StatusCode, $"{(int)confirmation.StatusCode}: {body}");
        Assert.Equal((true, false, true), await MethodsAsync(person));
    }

    /// <summary>
    ///     What a refused confirmation leaves: a configuration that is not active, no recovery code, and the
    ///     person's security stamp, so every token they hold, as it was (FR-AU-11).
    /// </summary>
    private async Task AssertNothingIsActivatedAsync(Person person, Person before)
    {
        await using var context = db.CreateContext();

        Assert.False(await context.TwoFactorAuths.AnyAsync(x => x.PersonId == person.Id && x.IsActive));
        Assert.Equal(0, await context.TwoFactorRecoveryCodes.CountAsync(x => x.TwoFactorAuth.PersonId == person.Id));
        Assert.Equal(before.SecurityStamp, (await PersonAsync(person)).SecurityStamp);
    }

    private Task<Person> SeedPersonAsync(string emailPrefix) =>
        Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = emailPrefix });

    /// <summary>
    ///     A pending configuration with the methods given, none included, and with <paramref name="withCode" />
    ///     one live code, <see cref="FirstCode" />, seeded since a mailed code's plaintext is never stored.
    /// </summary>
    private Task SeedPendingAsync(Person person, bool app, bool email, bool withCode = false) =>
        SeedAsync(person, active: false, app, email, withCode);

    /// <summary>As <see cref="SeedPendingAsync" />, for a configuration that is active or not.</summary>
    private async Task SeedAsync(Person person, bool active, bool app, bool email, bool withCode = false)
    {
        await using var context = db.CreateContext();

        var configuration = new TwoFactorAuth
        {
            PersonId = person.Id,
            IsActive = active,
            AppEnabled = app,
            EmailEnabled = email,
            TotpSecretEncrypted = app ? [1, 2, 3] : null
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

    private async Task<Person> PersonAsync(Person person)
    {
        await using var context = db.CreateContext();
        return await context.Persons.AsNoTracking().SingleAsync(x => x.Id == person.Id);
    }

    private async Task<TwoFactorAuth> ConfigurationAsync(Person person)
    {
        await using var context = db.CreateContext();
        return await context.TwoFactorAuths.AsNoTracking().SingleAsync(x => x.PersonId == person.Id);
    }

    /// <summary>The person's configuration as stored: whether it is active, and each of its methods.</summary>
    private async Task<(bool Active, bool App, bool Email)> MethodsAsync(Person person)
    {
        var configuration = await ConfigurationAsync(person);
        return (configuration.IsActive, configuration.AppEnabled, configuration.EmailEnabled);
    }

    private async Task<List<TwoFactorEmailCode>> CodesAsync(Person person)
    {
        await using var context = db.CreateContext();

        return await context.TwoFactorEmailCodes.AsNoTracking()
            .Where(code => code.TwoFactorAuth.PersonId == person.Id)
            .OrderBy(code => code.Id)
            .ToListAsync();
    }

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

    /// <summary>A host whose every context carries <paramref name="interceptors" />, and whose codes go to a recorder.</summary>
    private static Api StartApi(params IInterceptor[] interceptors)
    {
        var codes = new RecordingCodeSender();
        var host = WebApiHost<Program>.Start(new WebApiHostOptions
        {
            EnvironmentName = "local",
            ConfigureServices = services =>
            {
                services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(interceptors));
                services.AddSingleton<ITwoFactorEmailSender>(codes);
            }
        });

        return new Api(host, codes);
    }

    private sealed record Api(WebApiHost<Program> Host, RecordingCodeSender Codes) : IDisposable
    {
        public IReadOnlyList<Mail> Mailed(string email) =>
            [.. Codes.Sent.Where(mail => string.Equals(mail.Email, email, StringComparison.OrdinalIgnoreCase))];

        public void Dispose() => Host.Dispose();
    }
}
