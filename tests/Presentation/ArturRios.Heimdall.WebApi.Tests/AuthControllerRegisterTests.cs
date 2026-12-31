using System.Net;
using ArturRios.Configuration.Enums;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Output;
using ArturRios.Util.Http;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for POST /api/auth/register (UC-47). The response is the same for a free and a taken
// address by design, so each test also opens the database: a pending registration (never a person) is
// the main flow; its absence is AF-47b. The rows are written after the response, by
// RegistrationDispatcher, so every database assertion first waits for the queue to settle.
[Collection(nameof(FunctionalCollection))]
public class AuthControllerRegisterTests(PostgresFixture db) : WebApiTest<Program>(EnvironmentType.Local)
{
    private const string Password = Seeds.Password;

    private Task<HttpOutput<DataOutput<RegisterCommandOutput?>?>> RegisterAsync(
        string email, Guid? scopeId, string password = Password, string name = "New Person") =>
        Gateway.PostAsync<DataOutput<RegisterCommandOutput?>>(
            "/api/auth/register",
            new RegisterCommand { Name = name, Email = email, Password = password, ScopeId = scopeId });

    private async Task<List<Person>> PersonsWithEmailAsync(Scope scope, string email)
    {
        await using var context = db.CreateContext();

        return await context.Persons
            .Where(person => person.ScopeId == scope.Id && person.Email.ToLower() == email.ToLower())
            .ToListAsync();
    }

    private async Task<List<PendingRegistration>> PendingForAsync(Scope scope, string email)
    {
        await using var context = db.CreateContext();

        return await context.PendingRegistrations
            .Where(pending => pending.ScopeId == scope.Id && pending.Email.ToLower() == email.ToLower())
            .ToListAsync();
    }

    private async Task<int> VerificationTokensForAsync(Person person)
    {
        await using var context = db.CreateContext();

        return await context.EmailVerificationTokens.CountAsync(token => token.PersonId == person.Id);
    }

    /// <summary>
    ///     Waits until every registration requested so far has been worked through: the dispatcher takes
    ///     requests one at a time, in order, so once a sentinel registered last exists, every earlier
    ///     request has been processed — including those that rightly created nothing.
    /// </summary>
    private async Task SettleAsync()
    {
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { SelfRegistrationEnabled = true });
        var email = Seeds.UniqueEmail("sentinel");

        await RegisterAsync(email, scope.PublicId);

        await Poll.UntilAsync(
            async () => (await PendingForAsync(scope, email)).Count > 0,
            "The registration queue did not settle in time.");
    }

    private static void AssertGenericAcceptance(HttpOutput<DataOutput<RegisterCommandOutput?>?> response)
    {
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Contains(AuthMessages.RegistrationRequested, response.Body!.Messages);
        Assert.Empty(response.Body.Errors);
        Assert.NotNull(response.Body.Data);
    }

    [FunctionalFact]
    public async Task GivenAFreeAddressInAnOpenScope_WhenRegistering_ThenAcceptedAndOnlyAPendingRegistrationExists()
    {
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { SelfRegistrationEnabled = true });
        var email = Seeds.UniqueEmail("new");

        var response = await RegisterAsync(email, scope.PublicId);
        await SettleAsync();

        AssertGenericAcceptance(response);
        var pending = Assert.Single(await PendingForAsync(scope, email));
        Assert.Equal("New Person", pending.Name);
        Assert.Equal(scope.Id, pending.ScopeId);
        Assert.Empty(await PersonsWithEmailAsync(scope, email));
    }

    [FunctionalFact]
    public async Task GivenATakenAddress_WhenRegistering_ThenTheSameAnswerAndNoPendingRegistration()
    {
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { SelfRegistrationEnabled = true });
        var email = Seeds.UniqueEmail("taken");
        var existing = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { Email = email, MemberOf = scope });

        var response = await RegisterAsync(email.ToUpperInvariant(), scope.PublicId);
        await SettleAsync();

        AssertGenericAcceptance(response);
        Assert.Empty(await PendingForAsync(scope, email));
        Assert.Single(await PersonsWithEmailAsync(scope, email));
        Assert.Equal(0, await VerificationTokensForAsync(existing));
    }

    [FunctionalFact]
    public async Task GivenTheSameNewAddressTwice_WhenRegistering_ThenTwoPendingRegistrationsAndNoPerson()
    {
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { SelfRegistrationEnabled = true });
        var email = Seeds.UniqueEmail("twice");

        var first = await RegisterAsync(email, scope.PublicId);
        var second = await RegisterAsync(email, scope.PublicId);
        await SettleAsync();

        AssertGenericAcceptance(first);
        AssertGenericAcceptance(second);
        Assert.Equal(2, (await PendingForAsync(scope, email)).Count);
        Assert.Empty(await PersonsWithEmailAsync(scope, email));
    }

    [FunctionalFact]
    public async Task GivenAClosedScope_WhenRegistering_ThenForbiddenWithTheUnavailableMessage()
    {
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { SelfRegistrationEnabled = false });

        var response = await RegisterAsync(Seeds.UniqueEmail("closed"), scope.PublicId);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(AuthMessages.RegistrationUnavailable, response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenADeletedScope_WhenRegistering_ThenForbiddenWithTheUnavailableMessage()
    {
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { SelfRegistrationEnabled = true, IsDeleted = true });

        var response = await RegisterAsync(Seeds.UniqueEmail("deleted"), scope.PublicId);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(AuthMessages.RegistrationUnavailable, response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenAnUnknownScope_WhenRegistering_ThenForbiddenWithTheUnavailableMessage()
    {
        var response = await RegisterAsync(Seeds.UniqueEmail("nowhere"), Guid.NewGuid());

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(AuthMessages.RegistrationUnavailable, response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenAnAddressHermesCannotDeliverTo_WhenRegistering_ThenBadRequestAndNothingIsCreated()
    {
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { SelfRegistrationEnabled = true });
        var email = $"undotted-{Guid.NewGuid():N}@localdomain";

        var response = await RegisterAsync(email, scope.PublicId);
        await SettleAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(PersonMessages.EmailInvalid, response.Body!.Errors);
        Assert.Empty(await PendingForAsync(scope, email));
        Assert.Empty(await PersonsWithEmailAsync(scope, email));
    }

    [FunctionalFact]
    public async Task GivenAShortPassword_WhenRegistering_ThenBadRequestAndNothingIsCreated()
    {
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { SelfRegistrationEnabled = true });
        var email = Seeds.UniqueEmail("short");

        var response = await RegisterAsync(email, scope.PublicId, password: "1234567");
        await SettleAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(PersonMessages.PasswordTooShort, response.Body!.Errors);
        Assert.Empty(await PendingForAsync(scope, email));
        Assert.Empty(await PersonsWithEmailAsync(scope, email));
    }

    [FunctionalFact]
    public async Task GivenAnyRequest_WhenRegistering_ThenThePasswordIsNotEchoed()
    {
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { SelfRegistrationEnabled = true });

        var response = await RegisterAsync(Seeds.UniqueEmail("echo"), scope.PublicId);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.DoesNotContain(Password, System.Text.Json.JsonSerializer.Serialize(response.Body));
    }

    [FunctionalFact]
    public async Task GivenFourRegistrationsOfOneFreeAddress_WhenProcessed_ThenOnlyThreeArePending()
    {
        // Given — FR-SR-13: each pending registration is a confirmation mail to the address
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { SelfRegistrationEnabled = true });
        var email = Seeds.UniqueEmail("capped");

        // When
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            AssertGenericAcceptance(await RegisterAsync(email, scope.PublicId));
        }

        await SettleAsync();

        // Then — the fourth answered alike and created nothing
        Assert.Equal(PendingRegistration.MaxLivePerAddress, (await PendingForAsync(scope, email)).Count);
    }

    [FunctionalFact]
    public async Task GivenAScopeAtItsCapOfLivePendingRegistrations_WhenRegistering_ThenTheSameAnswerAndNothingStored()
    {
        // Given — #206: a scope already holding the default cap of live pending registrations
        var full = await Seeds.ScopeAsync(db, new ScopeOptions { SelfRegistrationEnabled = true });
        var open = await Seeds.ScopeAsync(db, new ScopeOptions { SelfRegistrationEnabled = true });

        await using (var context = db.CreateContext())
        {
            context.PendingRegistrations.AddRange(Enumerable.Range(0, RegistrationOptions.DefaultMaxPendingPerScope)
                .Select(i => new PendingRegistration
                {
                    ScopeId = full.Id,
                    Name = "Waiting",
                    Email = Seeds.UniqueEmail($"waiting{i}"),
                    PasswordHash = [1],
                    Salt = [2],
                    TokenHash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
                    ExpiresAt = DateTime.UtcNow.AddHours(12),
                    CreatedAt = DateTime.UtcNow
                }));
            await context.SaveChangesAsync();
        }

        var email = Seeds.UniqueEmail("capped-scope");

        // When — one registration into the full scope, and one into an open one to compare with
        var capped = await RegisterAsync(email, full.PublicId);
        var accepted = await RegisterAsync(Seeds.UniqueEmail("compare"), open.PublicId);
        await SettleAsync();

        // Then — answered exactly as the one that was stored, and nothing was stored for it
        AssertGenericAcceptance(capped);
        Assert.Equal(accepted.StatusCode, capped.StatusCode);
        Assert.Equal(accepted.Body!.Messages, capped.Body!.Messages);
        Assert.Empty(await PendingForAsync(full, email));

        await using var verification = db.CreateContext();
        Assert.Equal(
            RegistrationOptions.DefaultMaxPendingPerScope,
            await verification.PendingRegistrations.CountAsync(pending => pending.ScopeId == full.Id));
    }

    [FunctionalFact]
    public async Task GivenFourRegistrationsOfATakenAddress_WhenProcessed_ThenItsHolderIsSentThreeNotices()
    {
        // Given — FR-SR-14: the holder is told of an attempt at most three times a day
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { SelfRegistrationEnabled = true });
        var email = Seeds.UniqueEmail("noticed");
        await Seeds.PersonAsync(db, Roles.User, new PersonOptions { Email = email, MemberOf = scope });

        // When
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            AssertGenericAcceptance(await RegisterAsync(email, scope.PublicId, name: $"Attempt {attempt}"));
        }

        await SettleAsync();

        // Then — the budget recorded three, under the address's digest and never the address
        await using var context = db.CreateContext();
        var hash = AttemptNoticeBudget.AddressHashOf(email);
        var budget = await context.AttemptNoticeBudgets.SingleAsync(x => x.AddressHash == hash);

        Assert.Equal(AttemptNoticeBudget.MaxNotices, budget.NoticesSent);
        Assert.False(await context.AttemptNoticeBudgets.AnyAsync(x => x.AddressHash.Contains("@")));
    }

    [FunctionalFact]
    public async Task GivenANoPlanAccount_WhenAUserSelfRegisters_Then403NotAcceptingAccounts()
    {
        // Given — FR-BI-05: an account without an active plan takes no new users
        var account = await CustomerSeeds.AccountAsync(db, planId: null, status: CustomerAccountStatuses.NoPlan);
        var scope = await CustomerSeeds.BilledScopeAsync(
            db, account, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites });
        var email = Seeds.UniqueEmail("unbillable");

        // When
        var response = await RegisterAsync(email, scope.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(AuthMessages.ScopeNotAcceptingAccounts, response.Body!.Errors);
        await SettleAsync();
        Assert.Empty(await PendingForAsync(scope, email));
    }

    [FunctionalFact]
    public async Task GivenPastDue_WhenAnonymousRegisters_Then403WithTheGenericCopy()
    {
        // Given — FR-BI-05: the caller is anonymous, so the answer never says the payment is overdue
        var account = await CustomerSeeds.AccountAsync(db, status: CustomerAccountStatuses.PastDue);
        var scope = await CustomerSeeds.BilledScopeAsync(
            db, account, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites });
        var email = Seeds.UniqueEmail("overdue");

        // When
        var response = await RegisterAsync(email, scope.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(AuthMessages.ScopeNotAcceptingAccounts, response.Body!.Errors);
        Assert.DoesNotContain(CustomerAccountMessages.PaymentOverdue, response.Body!.Errors);
        await SettleAsync();
        Assert.Empty(await PendingForAsync(scope, email));
    }

    [FunctionalFact]
    public async Task GivenSuspended_WhenAnonymousRegisters_Then403WithTheGenericCopy()
    {
        // Given: the caller is anonymous, so the answer never mentions the suspension
        var account = await CustomerSeeds.AccountAsync(db, status: CustomerAccountStatuses.Suspended);
        var scope = await CustomerSeeds.BilledScopeAsync(
            db, account, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites });
        var email = Seeds.UniqueEmail("suspended");

        // When
        var response = await RegisterAsync(email, scope.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(AuthMessages.ScopeNotAcceptingAccounts, response.Body!.Errors);
        Assert.DoesNotContain(CustomerAccountMessages.AccountSuspended, response.Body!.Errors);
        await SettleAsync();
        Assert.Empty(await PendingForAsync(scope, email));
    }
}
