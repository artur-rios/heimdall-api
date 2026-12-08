using System.Net;
using ArturRios.Configuration.Enums;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Output;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.WebApi.Tests;

[Collection(nameof(FunctionalCollection))]
public class PersonControllerCreateUserTests(PostgresFixture db) : WebApiTest<Program>(EnvironmentType.Local)
{
    private static CreateUserCommand Command() => new()
    {
        Name = "User",
        Email = $"user-{Guid.NewGuid():N}@test.local",
        Password = "Str0ngPass!"
    };

    [FunctionalFact]
    public async Task GivenSystemAdmin_WhenPostScopePersons_ThenUserIsCreated()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));
        var command = Command();

        // When
        var response = await Gateway.PostAsync<DataOutput<CreatePersonCommandOutput?>>(
            $"/api/scopes/{scope.PublicId}/persons", command);

        // Then — response
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(scope.PublicId, response.Body?.Data?.ScopeId);

        // Then — a User with a SCOPE_USER row and a verification token
        await using var context = db.CreateContext();
        var person = await context.Persons.AsNoTracking().FirstAsync(p => p.Email == command.Email);
        Assert.Equal((long)Roles.User, person.RoleId);
        Assert.True(await context.ScopeUsers.AnyAsync(su => su.PersonId == person.Id && su.ScopeId == scope.Id));
        Assert.True(await context.EmailVerificationTokens.AnyAsync(t => t.PersonId == person.Id));
    }

    [FunctionalFact]
    public async Task GivenConcurrentCreatesOnOneAddress_WhenPostScopePersons_ThenExactlyOneSucceeds()
    {
        // Given one address and several requests for it at once, in the same scope. UC-06 checks the
        // address is free and then writes, and nothing serialised the two steps: every request read
        // "free" before any of them wrote, so all of them proceeded. The scope ended up with several
        // Users on one address, and since UC-11's lookup resolves one row and stops, all but one of
        // them could never log in — an account created successfully that cannot be used.
        //
        // ux_person_scope_user_email is what serialises them now. The losers are refused by the
        // index, and the handler reports that as AF-06a, so a caller cannot tell a lost race from
        // an address that was already taken when they asked.
        var scope = await Seeds.ScopeAsync(db);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        var email = $"contended-{Guid.NewGuid():N}@test.local";

        var attempts = Enumerable.Range(0, 4).Select(_ =>
            Gateway.PostAsync<DataOutput<CreatePersonCommandOutput?>>(
                $"/api/scopes/{scope.PublicId}/persons",
                new CreateUserCommand { Name = "Contended", Email = email, Password = "Str0ngPass!" }));

        var responses = await Task.WhenAll(attempts);

        // Then — exactly one row exists for the address in this scope
        await using var context = db.CreateContext();

        var persisted = await context.Persons
            .Where(person => person.Email == email && person.ScopeId == scope.Id)
            .ToListAsync();

        Assert.Single(persisted);

        // Then — exactly one caller was told it succeeded, and the rest got AF-06a's conflict rather
        // than a persistence failure
        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Created);

        foreach (var loser in responses.Where(r => r.StatusCode != HttpStatusCode.Created))
        {
            Assert.Equal(HttpStatusCode.Conflict, loser.StatusCode);
            Assert.Contains(PersonMessages.EmailAlreadyExists, loser.Body!.Errors);
        }
    }

    [FunctionalFact]
    public async Task GivenOwnerScopeAdmin_WhenPostScopePersons_ThenUserIsCreated()
    {
        // Given a ScopeAdmin who owns the scope, authenticated with their own person id
        var scope = await Seeds.ScopeAsync(db);
        var owner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "admin", Owns = [scope] });
        Authorize(TestTokens.For(owner.PublicId, (int)Roles.ScopeAdmin));
        var command = Command();

        // When
        var response = await Gateway.PostAsync<DataOutput<CreatePersonCommandOutput?>>(
            $"/api/scopes/{scope.PublicId}/persons", command);

        // Then — the row, not just the status. A handler that answered 201 and wrote nothing would
        // have passed on the status alone, and this test's name is a claim about what was created.
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        await using var context = db.CreateContext();

        var created = await context.Persons.AsNoTracking()
            .FirstOrDefaultAsync(person => person.Email == command.Email);

        Assert.NotNull(created);
        Assert.Equal((long)Roles.User, created.RoleId);
        Assert.True(await context.ScopeUsers
            .AnyAsync(membership => membership.PersonId == created.Id && membership.ScopeId == scope.Id));
    }

    [FunctionalFact]
    public async Task GivenScopeAdminNotOwner_WhenPostScopePersons_ThenForbidden()
    {
        // Given a ScopeAdmin who does NOT own the scope (AF-06e)
        var scope = await Seeds.ScopeAsync(db);
        var admin = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "admin" });
        Authorize(TestTokens.For(admin.PublicId, (int)Roles.ScopeAdmin));

        // When
        var response = await Gateway.PostAsync<DataOutput<CreatePersonCommandOutput?>>(
            $"/api/scopes/{scope.PublicId}/persons", Command());

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenMissingScope_WhenPostScopePersons_ThenNotFound()
    {
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        var response = await Gateway.PostAsync<DataOutput<CreatePersonCommandOutput?>>(
            $"/api/scopes/{Guid.NewGuid()}/persons", Command());

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenDuplicateEmailInScope_WhenPostScopePersons_ThenConflict()
    {
        // Given a scope where the email is already taken by a User
        var scope = await Seeds.ScopeAsync(db);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));
        var command = Command();
        var first = await Gateway.PostAsync<DataOutput<CreatePersonCommandOutput?>>(
            $"/api/scopes/{scope.PublicId}/persons", command);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        // When posting the same email again
        var response = await Gateway.PostAsync<DataOutput<CreatePersonCommandOutput?>>(
            $"/api/scopes/{scope.PublicId}/persons", command);

        // Then
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenDuplicateEmailInScopeDifferentCase_WhenPostScopePersons_ThenConflict()
    {
        // Given a scope where the email is already taken by a User (AF-06a is case-insensitive)
        var scope = await Seeds.ScopeAsync(db);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));
        var command = Command();
        var first = await Gateway.PostAsync<DataOutput<CreatePersonCommandOutput?>>(
            $"/api/scopes/{scope.PublicId}/persons", command);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        // When posting the same email in a different case
        var duplicate = new CreateUserCommand
        {
            Name = "User",
            Email = command.Email.ToUpperInvariant(),
            Password = "Str0ngPass!"
        };
        var response = await Gateway.PostAsync<DataOutput<CreatePersonCommandOutput?>>(
            $"/api/scopes/{scope.PublicId}/persons", duplicate);

        // Then
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenPlainUserCaller_WhenPostScopePersons_ThenForbidden()
    {
        var scope = await Seeds.ScopeAsync(db);
        Authorize(TestTokens.ForRole((int)Roles.User));

        var response = await Gateway.PostAsync<DataOutput<CreatePersonCommandOutput?>>(
            $"/api/scopes/{scope.PublicId}/persons", Command());

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenNoToken_WhenPostScopePersons_ThenUnauthorized()
    {
        var scope = await Seeds.ScopeAsync(db);

        var response = await Gateway.PostAsync<DataOutput<CreatePersonCommandOutput?>>(
            $"/api/scopes/{scope.PublicId}/persons", Command());

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // FR-BI-05: a billed scope's account takes no more users than its plan allows; an unbilled scope has no limit.

    [FunctionalFact]
    public async Task GivenABilledScopeAtItsUserLimit_WhenTheOwnerCreatesAUser_Then403UserLimitReached()
    {
        // Given
        var (scope, account) = await CustomerSeeds.ScopeAtUserLimitAsync(db);
        Authorize(TestTokens.For(await PublicIdOfAsync(account.PersonId!.Value), (int)Roles.ScopeAdmin, null, scope.PublicId));
        var command = Command();

        // When
        var response = await Gateway.PostAsync<DataOutput<CreatePersonCommandOutput?>>(
            $"/api/scopes/{scope.PublicId}/persons", command);

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(CustomerAccountMessages.UserLimitReached, response.Body!.Errors);
        await using var context = db.CreateContext();
        Assert.False(await context.Persons.AnyAsync(p => p.Email == command.Email));
    }

    [FunctionalFact]
    public async Task GivenAnUnbilledScope_WhenUsersAreCreated_ThenNoLimitApplies()
    {
        // Given — Review Focus 2: an unbilled scope with users already in it
        var scope = await Seeds.ScopeAsync(db);
        await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.PostAsync<DataOutput<CreatePersonCommandOutput?>>(
            $"/api/scopes/{scope.PublicId}/persons", Command());

        // Then
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private async Task<Guid> PublicIdOfAsync(long personId)
    {
        await using var context = db.CreateContext();
        return await context.Persons.Where(x => x.Id == personId).Select(x => x.PublicId).SingleAsync();
    }

    [FunctionalFact]
    public async Task GivenPastDue_WhenTheOwnerCreatesAUser_Then403PaymentOverdue()
    {
        // Given
        var account = await CustomerSeeds.AccountAsync(db, status: CustomerAccountStatuses.PastDue);
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        Authorize(TestTokens.For(await PublicIdOfAsync(account.PersonId!.Value), (int)Roles.ScopeAdmin, null, scope.PublicId));
        var command = Command();

        // When
        var response = await Gateway.PostAsync<DataOutput<CreatePersonCommandOutput?>>(
            $"/api/scopes/{scope.PublicId}/persons", command);

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(CustomerAccountMessages.PaymentOverdue, response.Body!.Errors);
        await using var context = db.CreateContext();
        Assert.False(await context.Persons.AnyAsync(p => p.Email == command.Email));
    }

    [FunctionalFact]
    public async Task GivenAFreeGrantThatLapsed_WhenTheOwnerCreatesAUser_Then403PaymentOverdue()
    {
        // Given an active complimentary account whose grant ended, before the pass has run (FR-BI-17)
        var account = await CustomerSeeds.AccountAsync(db);
        await using (var setup = db.CreateContext())
        {
            await setup.CustomerAccounts.Where(x => x.Id == account.Id).ExecuteUpdateAsync(x => x
                .SetProperty(a => a.IsComplimentary, true)
                .SetProperty(a => a.ComplimentaryUntil, DateTime.UtcNow.AddDays(-1)));
        }

        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        Authorize(TestTokens.For(await PublicIdOfAsync(account.PersonId!.Value), (int)Roles.ScopeAdmin, null, scope.PublicId));
        var command = Command();

        // When
        var response = await Gateway.PostAsync<DataOutput<CreatePersonCommandOutput?>>(
            $"/api/scopes/{scope.PublicId}/persons", command);

        // Then — told apart as an unpaid account, as a past-due one is
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(CustomerAccountMessages.PaymentOverdue, response.Body!.Errors);
        await using var context = db.CreateContext();
        Assert.False(await context.Persons.AnyAsync(p => p.Email == command.Email));
    }

    [FunctionalFact]
    public async Task GivenSuspended_WhenTheOwnerCreatesAUser_Then402AccountSuspended()
    {
        // Given
        var account = await CustomerSeeds.AccountAsync(db, status: CustomerAccountStatuses.Suspended);
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        Authorize(TestTokens.For(await PublicIdOfAsync(account.PersonId!.Value), (int)Roles.ScopeAdmin, null, scope.PublicId));
        var command = Command();

        // When
        var response = await Gateway.PostAsync<DataOutput<CreatePersonCommandOutput?>>(
            $"/api/scopes/{scope.PublicId}/persons", command);

        // Then
        Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
        Assert.Contains(CustomerAccountMessages.AccountSuspended, response.Body!.Errors);
        await using var context = db.CreateContext();
        Assert.False(await context.Persons.AnyAsync(p => p.Email == command.Email));
    }
}
