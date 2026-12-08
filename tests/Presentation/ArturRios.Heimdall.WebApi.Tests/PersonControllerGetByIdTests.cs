using System.Net;
using ArturRios.Configuration.Enums;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Output;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for GET /api/persons/{id} (UC-07, FR-PE-03/FR-PE-08): the main flow for each
// actor the use case allows, AF-07a (404), AF-07b (403), and the unauthenticated flow (401).
[Collection(nameof(FunctionalCollection))]
public class PersonControllerGetByIdTests(PostgresFixture db) : WebApiTest<Program>(EnvironmentType.Local)
{
    [FunctionalFact]
    public async Task GivenSystemAdmin_WhenGetPersonById_ThenReturnsPersonWithoutSecrets()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db);
        var person = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { EmailPrefix = "user", EmailVerified = false, MemberOf = scope });
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.GetAsync<DataOutput<PersonOutput?>>($"/api/persons/{person.PublicId}");

        // Then — response carries the person's public data
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(person.PublicId, response.Body?.Data?.Id);
        Assert.Equal(person.Email, response.Body?.Data?.Email);
        Assert.Equal((int)Roles.User, response.Body?.Data?.Role);
        Assert.Equal(scope.PublicId, response.Body?.Data?.ScopeId);
        Assert.False(response.Body?.Data?.TwoFactorEnabled);

        // Then — the row exists in the database; PersonOutput has no field for the hash or salt, so
        // neither can have travelled with the response
        await using var context = db.CreateContext();
        var stored = await context.Persons.AsNoTracking().FirstAsync(p => p.PublicId == person.PublicId);
        Assert.Equal(person.Email, stored.Email);
    }

    [FunctionalFact]
    public async Task GivenUserRequestingSelf_WhenGetPersonById_ThenReturnsPerson()
    {
        // Given a User authenticated as themselves
        var scope = await Seeds.ScopeAsync(db);
        var person = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { EmailPrefix = "user", EmailVerified = false, MemberOf = scope });
        Authorize(TestTokens.For(person.PublicId, (int)Roles.User));

        // When
        var response = await Gateway.GetAsync<DataOutput<PersonOutput?>>($"/api/persons/{person.PublicId}");

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(person.PublicId, response.Body?.Data?.Id);
    }

    [FunctionalFact]
    public async Task GivenUserRequestingAnotherPerson_WhenGetPersonById_ThenForbidden()
    {
        // Given two Users of the same scope (AF-07b)
        var scope = await Seeds.ScopeAsync(db);
        var actor = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { EmailPrefix = "user", EmailVerified = false, MemberOf = scope });
        var target = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { EmailPrefix = "user", EmailVerified = false, MemberOf = scope });
        Authorize(TestTokens.For(actor.PublicId, (int)Roles.User));

        // When
        var response = await Gateway.GetAsync<DataOutput<PersonOutput?>>($"/api/persons/{target.PublicId}");

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenOwnerScopeAdmin_WhenGetPersonById_ThenReturnsScopeUser()
    {
        // Given a ScopeAdmin who owns the User's scope
        var scope = await Seeds.ScopeAsync(db);
        var owner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "admin", Owns = [scope] });
        var target = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { EmailPrefix = "user", EmailVerified = false, MemberOf = scope });
        Authorize(TestTokens.For(owner.PublicId, (int)Roles.ScopeAdmin));

        // When
        var response = await Gateway.GetAsync<DataOutput<PersonOutput?>>($"/api/persons/{target.PublicId}");

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(target.PublicId, response.Body?.Data?.Id);
    }

    [FunctionalFact]
    public async Task GivenScopeAdminNotOwningScope_WhenGetPersonById_ThenForbidden()
    {
        // Given a ScopeAdmin who does not own the User's scope (AF-07b)
        var scope = await Seeds.ScopeAsync(db);
        var admin = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "admin" });
        var target = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { EmailPrefix = "user", EmailVerified = false, MemberOf = scope });
        Authorize(TestTokens.For(admin.PublicId, (int)Roles.ScopeAdmin));

        // When
        var response = await Gateway.GetAsync<DataOutput<PersonOutput?>>($"/api/persons/{target.PublicId}");

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenUnknownPersonId_WhenGetPersonById_ThenNotFound()
    {
        // Given (AF-07a)
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.GetAsync<DataOutput<PersonOutput?>>($"/api/persons/{Guid.NewGuid()}");

        // Then
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenDeletedPerson_WhenGetPersonByIdWithoutIncludeDeleted_ThenNotFound()
    {
        // Given a logically deleted person (FR-PE-08)
        var scope = await Seeds.ScopeAsync(db);
        var person = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { EmailPrefix = "user", IsDeleted = true, EmailVerified = false, MemberOf = scope });
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.GetAsync<DataOutput<PersonOutput?>>($"/api/persons/{person.PublicId}");

        // Then
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenDeletedPerson_WhenGetPersonByIdWithIncludeDeleted_ThenReturnsPerson()
    {
        // Given a logically deleted person (FR-PE-08)
        var scope = await Seeds.ScopeAsync(db);
        var person = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { EmailPrefix = "user", IsDeleted = true, EmailVerified = false, MemberOf = scope });
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.GetAsync<DataOutput<PersonOutput?>>(
            $"/api/persons/{person.PublicId}?includeDeleted=true");

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Body?.Data?.IsDeleted);
    }

    [FunctionalFact]
    public async Task GivenNoToken_WhenGetPersonById_ThenUnauthorized()
    {
        // Given a person but no bearer token on the gateway
        var scope = await Seeds.ScopeAsync(db);
        var person = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { EmailPrefix = "user", EmailVerified = false, MemberOf = scope });

        // When
        var response = await Gateway.GetAsync<DataOutput<PersonOutput?>>($"/api/persons/{person.PublicId}");

        // Then
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenPersonWithActiveTwoFactor_WhenGetPersonById_ThenTwoFactorEnabledIsTrue()
    {
        // Given a person whose two-factor configuration has been confirmed
        var scope = await Seeds.ScopeAsync(db);
        var person = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { EmailPrefix = "user", EmailVerified = false, MemberOf = scope });
        await using var context = db.CreateContext();
        context.TwoFactorAuths.Add(new TwoFactorAuth
        {
            PersonId = person.Id,
            AppEnabled = true,
            IsActive = true
        });
        await context.SaveChangesAsync();
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.GetAsync<DataOutput<PersonOutput?>>($"/api/persons/{person.PublicId}");

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Body?.Data?.TwoFactorEnabled);
    }

    [FunctionalFact]
    public async Task GivenASuspendedScope_WhenACoOwnerReadsAUserById_Then402()
    {
        // Given a User of a scope billed to a suspended account, and a co-owner who is not the holder (AF-07c)
        var account = await CustomerSeeds.AccountAsync(db, status: CustomerAccountStatuses.Suspended);
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        var coOwner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "coowner", Owns = [scope] });
        var target = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { EmailPrefix = "user", MemberOf = scope });
        Authorize(TestTokens.For(coOwner.PublicId, (int)Roles.ScopeAdmin));

        // When
        var response = await Gateway.GetAsync<DataOutput<PersonOutput?>>($"/api/persons/{target.PublicId}");

        // Then
        Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
        Assert.Contains(CustomerAccountMessages.AccountSuspended, response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenASuspendedScope_WhenTheHolderReadsAUserById_ThenAnswered()
    {
        // Given a User of a scope billed to a suspended account, read by the account's holder
        var account = await CustomerSeeds.AccountAsync(db, status: CustomerAccountStatuses.Suspended);
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        var holder = await CustomerSeeds.HolderAsync(db, account);
        var target = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { EmailPrefix = "user", MemberOf = scope });
        Authorize(TestTokens.For(holder.PublicId, (int)Roles.ScopeAdmin));

        // When
        var response = await Gateway.GetAsync<DataOutput<PersonOutput?>>($"/api/persons/{target.PublicId}");

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(target.PublicId, response.Body!.Data!.Id);
    }
}
