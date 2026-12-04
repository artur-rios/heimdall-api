using System.Net;
using ArturRios.Configuration.Enums;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Output;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for GET /api/persons/me/deletion-impact and GET /api/persons/{id}/deletion-impact: what
// deleting or erasing a person takes with them. A billed scope nobody else owns is deleted, one somebody else
// owns stays, frozen until someone pays, and an unbilled scope nobody else owns blocks the deletion (NFR-12).
[Collection(nameof(FunctionalCollection))]
public class PersonControllerDeletionImpactTests(PostgresFixture db) : WebApiTest<Program>(EnvironmentType.Local)
{
    private async Task<DeletionImpactOutput> MyImpactAsync(Person person)
    {
        Authorize(TestTokens.For(person.PublicId, (int)person.RoleId));
        var response = await Gateway.GetAsync<DataOutput<DeletionImpactOutput?>>("/api/persons/me/deletion-impact");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response.Body!.Data!;
    }

    [FunctionalFact]
    public async Task GivenACustomerWithASoleAndACoOwnedScope_WhenImpactIsRead_ThenOneDeletedOneFrozenWithTheOtherOwner()
    {
        // Given
        var account = await CustomerSeeds.AccountAsync(db);
        var sole = await CustomerSeeds.BilledScopeAsync(db, account, new ScopeOptions { Name = $"Sole {Guid.NewGuid():N}" });
        await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = sole });
        var shared = await CustomerSeeds.BilledScopeAsync(db, account, new ScopeOptions { Name = $"Shared {Guid.NewGuid():N}" });
        await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Name = "Grace", Owns = [shared] });
        var holder = await CustomerSeeds.HolderAsync(db, account);

        // When
        var impact = await MyImpactAsync(holder);

        // Then
        var deleted = Assert.Single(impact.Deleted);
        Assert.Equal(sole.PublicId, deleted.Id);
        Assert.Equal(sole.Name, deleted.Name);
        Assert.Equal(1, deleted.Users);
        Assert.Equal(0, deleted.Applications);
        Assert.Empty(deleted.OtherOwners);
        var frozen = Assert.Single(impact.Frozen);
        Assert.Equal(shared.PublicId, frozen.Id);
        Assert.Equal(["Grace"], frozen.OtherOwners);
        Assert.Empty(impact.Blocking);
    }

    [FunctionalFact]
    public async Task GivenAnUnbilledScopeTheyAloneOwn_WhenImpactIsRead_ThenItIsBlocking()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db);
        var owner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [scope] });

        // When
        var impact = await MyImpactAsync(owner);

        // Then
        Assert.Equal(scope.PublicId, Assert.Single(impact.Blocking).Id);
        Assert.Empty(impact.Deleted);
        Assert.Empty(impact.Frozen);
    }

    [FunctionalFact]
    public async Task GivenAPersonWhoOwnsNothing_WhenImpactIsRead_ThenItIsEmpty()
    {
        var user = await Seeds.PersonAsync(db, Roles.User);

        var impact = await MyImpactAsync(user);

        Assert.Empty(impact.Deleted);
        Assert.Empty(impact.Frozen);
        Assert.Empty(impact.Blocking);
    }

    [FunctionalFact]
    public async Task GivenASystemAdmin_WhenReadingAPersonsImpact_ThenItIsReturned()
    {
        // Given
        var account = await CustomerSeeds.AccountAsync(db);
        var sole = await CustomerSeeds.BilledScopeAsync(db, account);
        var holder = await CustomerSeeds.HolderAsync(db, account);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.GetAsync<DataOutput<DeletionImpactOutput?>>(
            $"/api/persons/{holder.PublicId}/deletion-impact");

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(sole.PublicId, Assert.Single(response.Body!.Data!.Deleted).Id);
    }

    [FunctionalFact]
    public async Task GivenAUser_WhenReadingAnotherPersonsImpact_Then403()
    {
        // Given
        var other = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        var user = await Seeds.PersonAsync(db, Roles.User);
        Authorize(TestTokens.For(user.PublicId, (int)Roles.User));

        // When
        var response = await Gateway.GetAsync<DataOutput<DeletionImpactOutput?>>(
            $"/api/persons/{other.PublicId}/deletion-impact");

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenARestrictedPerson_WhenReadingTheirOwnImpact_ThenItIsReturned()
    {
        // Given — a data-subject right: shown before they erase their account, which a restricted person may do
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { RestrictedAt = DateTime.UtcNow });
        Authorize(TestTokens.For(person.PublicId, (int)Roles.ScopeAdmin));

        // When
        var response = await Gateway.GetAsync<DataOutput<DeletionImpactOutput?>>("/api/persons/me/deletion-impact");

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // A co-owner's deletion leaves a scope another customer pays for as it is: it is neither deleted nor frozen.
    [FunctionalFact]
    public async Task GivenACoOwnerOfAnotherCustomersScope_WhenImpactIsRead_ThenItIsNotListed()
    {
        // Given
        var account = await CustomerSeeds.AccountAsync(db);
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        await CustomerSeeds.HolderAsync(db, account);
        var coOwner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [scope] });

        // When
        var impact = await MyImpactAsync(coOwner);

        // Then
        Assert.Empty(impact.Deleted);
        Assert.Empty(impact.Frozen);
        Assert.Empty(impact.Blocking);
    }
}
