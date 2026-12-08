using System.Net;
using System.Text.Json;
using ArturRios.Configuration.Enums;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Output;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.WebApi.Tests;

[Collection(nameof(FunctionalCollection))]
public class ScopeControllerViewTests(PostgresFixture db) : WebApiTest<Program>(EnvironmentType.Local)
{
    private static string UniqueName() => $"scope-{Guid.NewGuid():N}";

    // GET /api/scopes — list (System Admin: every scope; Scope Admin: the scopes they own)

    [FunctionalFact]
    public async Task GivenSystemAdmin_WhenGetScopesFilteredByName_ThenReturnsMatchingScope()
    {
        // Given a uniquely named scope so the shared database stays deterministic
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { Name = UniqueName(), Description = "A scope" });
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.GetAsync<PaginatedOutput<ScopeOutput>>(
            $"/api/scopes?name={scope.Name}&pageNumber=1&pageSize=10");

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, response.Body?.TotalItems);
        Assert.Equal(scope.PublicId, Assert.Single(response.Body!.Data!).Id);
    }

    [FunctionalFact]
    public async Task GivenAPageNumberWhoseOffsetOverflows_WhenGetScopes_ThenBadRequestRatherThanAServerError()
    {
        // Given a non-empty listing — the pagination helper only computes the offset when there is
        // something to page — and a page number whose (pageNumber - 1) * pageSize wraps past
        // int.MaxValue into a negative OFFSET
        await Seeds.ScopeAsync(db, new ScopeOptions { Name = UniqueName(), Description = "A scope" });
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.GetAsync<PaginatedOutput<ScopeOutput>>(
            "/api/scopes?pageNumber=30000000&pageSize=100");

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(PaginationMessages.InvalidPageNumber, response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenScopeAdmin_WhenGetScopes_ThenOnlyTheScopesTheyOwnAreListed()
    {
        // Given two scopes sharing a unique prefix, only one of them owned by the caller. Ownership
        // is read from the database, not from the token: this token carries no owned-scope claim.
        var prefix = UniqueName();
        var owned = await Seeds.ScopeAsync(db, new ScopeOptions { Name = $"{prefix}-owned", Description = "A scope" });
        await Seeds.ScopeAsync(db, new ScopeOptions { Name = $"{prefix}-other", Description = "A scope" });
        var owner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "admin", Owns = [owned] });
        Authorize(TestTokens.For(owner.PublicId, (int)Roles.ScopeAdmin));

        // When
        var response = await Gateway.GetAsync<PaginatedOutput<ScopeOutput>>(
            $"/api/scopes?name={prefix}&pageNumber=1&pageSize=10");

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, response.Body?.TotalItems);
        Assert.Equal(owned.PublicId, Assert.Single(response.Body!.Data!).Id);
    }

    [FunctionalFact]
    public async Task GivenScopeAdminOwningNothing_WhenGetScopes_ThenAnEmptyPage()
    {
        // Given a Scope Admin who owns no scope at all, while other scopes exist
        await Seeds.ScopeAsync(db, new ScopeOptions { Name = UniqueName(), Description = "A scope" });
        var admin = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "admin" });
        Authorize(TestTokens.For(admin.PublicId, (int)Roles.ScopeAdmin));

        // When
        var response = await Gateway.GetAsync<PaginatedOutput<ScopeOutput>>("/api/scopes?pageNumber=1&pageSize=10");

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, response.Body?.TotalItems);
    }

    [FunctionalFact]
    public async Task GivenUser_WhenGetScopes_ThenForbidden()
    {
        // Given
        Authorize(TestTokens.ForRole((int)Roles.User));

        // When
        var response = await Gateway.GetAsync<PaginatedOutput<ScopeOutput>>("/api/scopes?pageNumber=1&pageSize=10");

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenNoToken_WhenGetScopes_ThenUnauthorized()
    {
        // Given no bearer token on the gateway

        // When
        var response = await Gateway.GetAsync<PaginatedOutput<ScopeOutput>>("/api/scopes?pageNumber=1&pageSize=10");

        // Then
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // GET /api/scopes/{id} — view by id (any authenticated actor)

    [FunctionalFact]
    public async Task GivenExistingScope_WhenGetScopeById_ThenReturnsScope()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { Name = UniqueName(), Description = "A scope" });
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.GetAsync<DataOutput<ScopeOutput?>>($"/api/scopes/{scope.PublicId}");

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(scope.PublicId, response.Body?.Data?.Id);
        Assert.Equal(scope.Name, response.Body?.Data?.Name);
    }

    [FunctionalFact]
    public async Task GivenUnknownScopeId_WhenGetScopeById_ThenNotFound()
    {
        // Given
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.GetAsync<DataOutput<ScopeOutput?>>($"/api/scopes/{Guid.NewGuid()}");

        // Then
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenScopeAdminOwningScope_WhenGetScopeById_ThenReturnsScope()
    {
        // Given a Scope Admin who owns the scope
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { Name = UniqueName(), Description = "A scope" });
        var owner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "admin", Owns = [scope] });
        Authorize(TestTokens.For(owner.PublicId, (int)Roles.ScopeAdmin));

        // When
        var response = await Gateway.GetAsync<DataOutput<ScopeOutput?>>($"/api/scopes/{scope.PublicId}");

        // Then — response
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(scope.PublicId, response.Body?.Data?.Id);
        Assert.Contains(owner.PublicId, response.Body!.Data!.OwnerIds);

        // Then — the ownership row the rule read is in the database
        await using var context = db.CreateContext();
        Assert.True(await context.ScopeOwners
            .AsNoTracking()
            .AnyAsync(row => row.ScopeId == scope.Id && row.PersonId == owner.Id));
    }

    [FunctionalFact]
    public async Task GivenScopeAdminNotOwningScope_WhenGetScopeById_ThenForbidden()
    {
        // Given a Scope Admin who owns no part of the requested scope (AF-02b)
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { Name = UniqueName(), Description = "A scope" });
        var admin = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "admin" });
        Authorize(TestTokens.For(admin.PublicId, (int)Roles.ScopeAdmin));

        // When
        var response = await Gateway.GetAsync<DataOutput<ScopeOutput?>>($"/api/scopes/{scope.PublicId}");

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Null(response.Body?.Data);
    }

    [FunctionalFact]
    public async Task GivenUserOfScope_WhenGetScopeById_ThenReturnsScope()
    {
        // Given a User who belongs to the scope
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { Name = UniqueName(), Description = "A scope" });
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { EmailPrefix = "user", EmailVerified = false, MemberOf = scope });
        Authorize(TestTokens.For(member.PublicId, (int)Roles.User, scope.PublicId));

        // When
        var response = await Gateway.GetAsync<DataOutput<ScopeOutput?>>($"/api/scopes/{scope.PublicId}");

        // Then — response
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(scope.PublicId, response.Body?.Data?.Id);

        // Then — the membership row the rule read is in the database
        await using var context = db.CreateContext();
        Assert.True(await context.ScopeUsers
            .AsNoTracking()
            .AnyAsync(row => row.ScopeId == scope.Id && row.PersonId == member.Id));
    }

    [FunctionalFact]
    public async Task GivenUserOfAnotherScope_WhenGetScopeById_ThenForbidden()
    {
        // Given a User who belongs to a different scope than the one requested (AF-02b)
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { Name = UniqueName(), Description = "A scope" });
        var otherScope = await Seeds.ScopeAsync(db, new ScopeOptions { Name = UniqueName(), Description = "A scope" });
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { EmailPrefix = "user", EmailVerified = false, MemberOf = otherScope });
        Authorize(TestTokens.For(member.PublicId, (int)Roles.User, otherScope.PublicId));

        // When
        var response = await Gateway.GetAsync<DataOutput<ScopeOutput?>>($"/api/scopes/{scope.PublicId}");

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenNoToken_WhenGetScopeById_ThenUnauthorized()
    {
        // Given a scope but no bearer token on the gateway
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { Name = UniqueName(), Description = "A scope" });

        // When
        var response = await Gateway.GetAsync<DataOutput<ScopeOutput?>>($"/api/scopes/{scope.PublicId}");

        // Then
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenAnInviteOnlyScope_WhenViewedAndListed_ThenTheModeIsByNameAndSelfRegistrationIsClosed()
    {
        // Given an invite-only scope: closed to UC-47, so an older client must not offer codeless sign-up
        // (FR-RI-02)
        var name = UniqueName();
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions
        {
            Name = name,
            RegistrationMode = RegistrationModes.InviteOnly
        });
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var view = await Gateway.Client.GetAsync($"/api/scopes/{scope.PublicId}");
        var list = await Gateway.Client.GetAsync($"/api/scopes?name={name}&pageNumber=1&pageSize=10");

        // Then
        using var viewed = JsonDocument.Parse(await view.Content.ReadAsStringAsync());
        using var listed = JsonDocument.Parse(await list.Content.ReadAsStringAsync());

        foreach (var data in new[] { viewed.RootElement.GetProperty("data"), listed.RootElement.GetProperty("data")[0] })
        {
            Assert.Equal("InviteOnly", data.GetProperty("registrationMode").GetString());
            Assert.False(data.GetProperty("selfRegistrationEnabled").GetBoolean());
        }
    }

    [FunctionalFact]
    public async Task GivenASuspendedScope_WhenACoOwnerReadsTheScope_Then402()
    {
        // Given a scope billed to a suspended account, and a co-owner who is not the holder
        var account = await CustomerSeeds.AccountAsync(db, status: CustomerAccountStatuses.Suspended);
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        var coOwner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "coowner", Owns = [scope] });
        Authorize(TestTokens.For(coOwner.PublicId, (int)Roles.ScopeAdmin));

        // When
        var response = await Gateway.GetAsync<DataOutput<ScopeOutput?>>($"/api/scopes/{scope.PublicId}");

        // Then
        Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
        Assert.Contains(CustomerAccountMessages.AccountSuspended, response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenASuspendedScope_WhenTheHolderReadsTheScope_ThenAnswered()
    {
        // Given the holder of an account whose scope is suspended
        var account = await CustomerSeeds.AccountAsync(db, status: CustomerAccountStatuses.Suspended);
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        var holder = await CustomerSeeds.HolderAsync(db, account);
        Authorize(TestTokens.For(holder.PublicId, (int)Roles.ScopeAdmin));

        // When
        var response = await Gateway.GetAsync<DataOutput<ScopeOutput?>>($"/api/scopes/{scope.PublicId}");

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(scope.PublicId, response.Body!.Data!.Id);
    }

    [FunctionalFact]
    public async Task GivenASuspendedScope_WhenListed_ThenItIsListed()
    {
        // Given the holder of an account whose scope is suspended, and a co-owner
        var account = await CustomerSeeds.AccountAsync(db, status: CustomerAccountStatuses.Suspended);
        var scope = await CustomerSeeds.BilledScopeAsync(db, account, new ScopeOptions { Name = UniqueName() });
        var coOwner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "coowner", Owns = [scope] });
        Authorize(TestTokens.For(coOwner.PublicId, (int)Roles.ScopeAdmin));

        // When
        var response = await Gateway.GetAsync<PaginatedOutput<ScopeOutput>>(
            $"/api/scopes?name={scope.Name}&pageNumber=1&pageSize=10");

        // Then - listings are untouched: the suspended scope is listed
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(scope.PublicId, Assert.Single(response.Body!.Data!).Id);
    }
}
