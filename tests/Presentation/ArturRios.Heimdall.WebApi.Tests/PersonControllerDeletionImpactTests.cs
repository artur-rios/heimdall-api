using System.Net;
using ArturRios.Configuration.Enums;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Output;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;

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

    // UC-10's purge also removes the billed scopes they alone own that are already logically deleted, and every
    // member of each, deleted or not: the permanent preview names all of it.
    [FunctionalFact]
    public async Task GivenASoftDeletedBilledScopeTheyAloneOwn_WhenThePermanentImpactIsRead_ThenItIsListedWithEveryMember()
    {
        // Given a live billed scope with a deleted User, and a logically deleted one with a live User
        var account = await CustomerSeeds.AccountAsync(db);
        var live = await CustomerSeeds.BilledScopeAsync(db, account, new ScopeOptions { Name = $"Live {Guid.NewGuid():N}" });
        await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = live });
        await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = live, IsDeleted = true });
        var gone = await CustomerSeeds.BilledScopeAsync(
            db, account, new ScopeOptions { Name = $"Gone {Guid.NewGuid():N}", IsDeleted = true });
        await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = gone });
        var holder = await CustomerSeeds.HolderAsync(db, account);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var permanent = await Gateway.GetAsync<DataOutput<DeletionImpactOutput?>>(
            $"/api/persons/{holder.PublicId}/deletion-impact?permanent=true");
        var logical = await Gateway.GetAsync<DataOutput<DeletionImpactOutput?>>(
            $"/api/persons/{holder.PublicId}/deletion-impact");

        // Then
        Assert.Equal(HttpStatusCode.OK, permanent.StatusCode);
        var deleted = permanent.Body!.Data!.Deleted;
        Assert.Equal([gone.PublicId, live.PublicId], deleted.Select(x => x.Id));
        Assert.Equal(1, deleted[0].Users);
        Assert.Equal(2, deleted[1].Users);
        var logicalDeleted = Assert.Single(logical.Body!.Data!.Deleted);
        Assert.Equal(live.PublicId, logicalDeleted.Id);
        Assert.Equal(1, logicalDeleted.Users);
    }

    [FunctionalFact]
    public async Task GivenALiveSubscription_WhenTheImpactIsRead_ThenSubscriptionBlocksIsTrue()
    {
        // Given
        var account = await CustomerSeeds.AccountAsync(db);
        var holder = await CustomerSeeds.HolderAsync(db, account);
        var without = await MyImpactAsync(holder);
        await using (var context = db.CreateContext())
        {
            await context.CustomerAccounts.Where(x => x.Id == account.Id)
                .ExecuteUpdateAsync(x => x.SetProperty(a => a.BillingSubscriptionId, $"sub_{Guid.NewGuid():N}"));
        }

        // When
        var mine = await MyImpactAsync(holder);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));
        var others = await Gateway.GetAsync<DataOutput<DeletionImpactOutput?>>(
            $"/api/persons/{holder.PublicId}/deletion-impact?permanent=true");

        // Then
        Assert.False(without.SubscriptionBlocks);
        Assert.True(mine.SubscriptionBlocks);
        Assert.True(others.Body!.Data!.SubscriptionBlocks);
    }
}
