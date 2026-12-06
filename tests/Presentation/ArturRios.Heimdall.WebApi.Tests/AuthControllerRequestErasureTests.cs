using System.Net;
using ArturRios.Configuration.Enums;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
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

// Functional tests for POST /api/auth/erasure-request and GET /api/auth/erasure-requests (UC-42,
// UC-43) over the real pipeline. The behaviours that matter end to end are that a bearer token
// alone cannot trigger an irreversible operation, that the subject is always the caller, that a
// blocked request is still recorded with its deadline running, that a request lifts the subject's
// own restriction rather than waiting behind it, and that the queue is System Admin only.
[Collection(nameof(FunctionalCollection))]
public class AuthControllerRequestErasureTests(PostgresFixture db) : WebApiTest<Program>(EnvironmentType.Local)
{
    private const string Password = Seeds.Password;


    private async Task<Person> ReloadAsync(Person person)
    {
        await using var context = db.CreateContext();
        return await context.Persons.SingleAsync(x => x.Id == person.Id);
    }

    [FunctionalFact]
    public async Task GivenTheirPassword_WhenRequestingErasure_ThenTheRequestIsRecordedAndTheyAreSuspended()
    {
        var person = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { Name = "Ada", EmailPrefix = "ada" });
        Authorize(TestTokens.For(person.PublicId, (int)Roles.User));

        var response = await Gateway.PostAsync<DataOutput<RequestErasureCommandOutput?>>(
            "/api/auth/erasure-request", new { password = Password });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(person.PublicId, response.Body?.Data?.Id);
        Assert.False(response.Body?.Data?.Blocked);

        var stored = await ReloadAsync(person);

        Assert.True(stored.IsDeleted);
        Assert.Equal((int)DeletionKinds.SubjectRequested, stored.DeletionKind);
        Assert.NotNull(stored.ErasureRequestedAt);
        Assert.NotNull(stored.ErasureDueAt);

        // Suspended but not yet erased: the pass carries that out on the deadline
        Assert.Equal("Ada", stored.Name);
        Assert.Null(stored.AnonymisedAt);
    }

    [FunctionalFact]
    public async Task GivenTheWrongPassword_WhenRequestingErasure_ThenNothingChanges()
    {
        // A valid session is not proof the person is present
        var person = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { Name = "Ada", EmailPrefix = "ada" });
        Authorize(TestTokens.For(person.PublicId, (int)Roles.User));

        var response = await Gateway.PostAsync<DataOutput<RequestErasureCommandOutput?>>(
            "/api/auth/erasure-request", new { password = "wrong" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal([AuthMessages.PasswordOrCodeIncorrect], response.Body!.Errors);

        var stored = await ReloadAsync(person);

        Assert.False(stored.IsDeleted);
        Assert.Null(stored.ErasureRequestedAt);
    }

    [FunctionalFact]
    public async Task GivenNoToken_WhenRequestingErasure_ThenUnauthorized()
    {
        var response = await Gateway.PostAsync<DataOutput<RequestErasureCommandOutput?>>(
            "/api/auth/erasure-request", new { password = Password });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenTheLastOwnerOfAScope_WhenRequestingErasure_ThenItIsRecordedButBlocked()
    {
        var scope = await Seeds.ScopeAsync(db);
        var owner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Name = "Ada", EmailPrefix = "ada", Owns = [scope] });
        Authorize(TestTokens.For(owner.PublicId, (int)Roles.ScopeAdmin));

        var response = await Gateway.PostAsync<DataOutput<RequestErasureCommandOutput?>>(
            "/api/auth/erasure-request", new { password = Password });

        // A success: the request was accepted and the clock is running. Answering 4xx would tell the
        // subject their right had been refused when it has not.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Body?.Data?.Blocked);

        var stored = await ReloadAsync(owner);

        Assert.NotNull(stored.ErasureRequestedAt);
        Assert.Equal(ErasureMessages.BlockedByLastScopeOwnership, stored.ErasureBlockedReason);

        // NFR-12 holds: the scope keeps its owner
        Assert.False(stored.IsDeleted);
    }

    [FunctionalFact]
    public async Task GivenARestrictedPerson_WhenRequestingErasure_ThenTheRestrictionIsLiftedAndTheLiftAudited()
    {
        // NFR-24 keeps a restricted record out of the anonymisation pass, so a request left behind
        // the restriction would wait unerased while its deadline ran out
        var person = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { Name = "Ada", EmailPrefix = "ada", RestrictedAt = DateTime.UtcNow.AddDays(-3) });
        Authorize(TestTokens.For(person.PublicId, (int)Roles.User));

        var response = await Gateway.PostAsync<DataOutput<RequestErasureCommandOutput?>>(
            "/api/auth/erasure-request", new { password = Password });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Body?.Data?.RestrictionLifted);

        var stored = await ReloadAsync(person);

        Assert.True(stored.IsDeleted);
        Assert.NotNull(stored.ErasureRequestedAt);
        Assert.Null(stored.ProcessingRestrictedAt);
        Assert.Null(stored.RestrictionGround);

        // The subject lifted their own, so no Art. 18(3) notice is owed or recorded (UC-45)
        Assert.Null(stored.RestrictionLiftNotifiedAt);

        // The trail shows both: the request, and the lift under the name a reader looking for lifts
        // searches
        await using var context = db.CreateContext();
        var actions = await context.AuditLogs.AsNoTracking()
            .Where(a => a.TargetId == person.PublicId && a.Succeeded)
            .Select(a => a.Action)
            .ToListAsync();

        Assert.Contains(nameof(RequestErasureCommand), actions);
        Assert.Contains(nameof(LiftProcessingRestrictionCommand), actions);
    }

    [FunctionalFact]
    public async Task GivenAnUnrestrictedPerson_WhenRequestingErasure_ThenNoLiftIsReportedOrAudited()
    {
        var person = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { Name = "Ada", EmailPrefix = "ada" });
        Authorize(TestTokens.For(person.PublicId, (int)Roles.User));

        var response = await Gateway.PostAsync<DataOutput<RequestErasureCommandOutput?>>(
            "/api/auth/erasure-request", new { password = Password });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Body?.Data?.RestrictionLifted);

        await using var context = db.CreateContext();

        Assert.False(await context.AuditLogs.AnyAsync(a =>
            a.TargetId == person.PublicId && a.Action == nameof(LiftProcessingRestrictionCommand)));
    }

    [FunctionalFact]
    public async Task GivenARestrictedLastOwnerOfAScope_WhenRequestingErasure_ThenTheRestrictionIsLiftedThoughBlocked()
    {
        // AF-42d: the suspension waits for an ownership transfer; the restriction does not
        var scope = await Seeds.ScopeAsync(db);
        var owner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Name = "Ada", EmailPrefix = "ada", RestrictedAt = DateTime.UtcNow.AddDays(-3), Owns = [scope] });
        Authorize(TestTokens.For(owner.PublicId, (int)Roles.ScopeAdmin));

        var response = await Gateway.PostAsync<DataOutput<RequestErasureCommandOutput?>>(
            "/api/auth/erasure-request", new { password = Password });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Body?.Data?.Blocked);
        Assert.True(response.Body?.Data?.RestrictionLifted);

        var stored = await ReloadAsync(owner);

        Assert.False(stored.IsDeleted);
        Assert.Null(stored.ProcessingRestrictedAt);
    }

    [FunctionalFact]
    public async Task GivenARestrictedPersonsRequestPastItsDeadline_WhenAnonymising_ThenTheRecordIsErased()
    {
        // The point of lifting: once the deadline arrives, the pass treats the record like any other
        var person = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { Name = "Ada", EmailPrefix = "ada", RestrictedAt = DateTime.UtcNow.AddDays(-3) });
        Authorize(TestTokens.For(person.PublicId, (int)Roles.User));

        var response = await Gateway.PostAsync<DataOutput<RequestErasureCommandOutput?>>(
            "/api/auth/erasure-request", new { password = Password });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // The deadline is stored rather than derived, so bringing it forward stands in for the wait
        await using (var context = db.CreateContext())
        {
            // A targeted write, as the application makes it: a whole-row save ignores the column (#237).
            await context.Persons.Where(x => x.Id == person.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.ErasureDueAt, DateTime.UtcNow.AddMinutes(-1)));
        }

        await using (var context = db.CreateContext())
        {
            var pass = await IdentityAnonymisationTests.Handler(context)
                .HandleAsync(new AnonymiseExpiredDeletionsCommand());

            Assert.True(pass.Success);
        }

        var erased = await ReloadAsync(person);

        Assert.NotNull(erased.AnonymisedAt);
        Assert.Equal(IdentityAnonymiser.AnonymisedName, erased.Name);
    }

    [FunctionalFact]
    public async Task GivenARequestAlreadyMade_WhenRequestingAgain_ThenConflict()
    {
        var person = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { Name = "Ada", EmailPrefix = "ada" });
        Authorize(TestTokens.For(person.PublicId, (int)Roles.User));

        await Gateway.PostAsync<DataOutput<RequestErasureCommandOutput?>>(
            "/api/auth/erasure-request", new { password = Password });

        // The token still reaches the handler although the first request suspended the identity:
        // the endpoint is a data subject right, which the liveness filter leaves to the use case
        // (DataSubjectRightAttribute). So the answer is AF-42c's own.
        var second = await Gateway.PostAsync<DataOutput<RequestErasureCommandOutput?>>(
            "/api/auth/erasure-request", new { password = Password });

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Contains(ErasureMessages.ErasureAlreadyRequested, second.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenASystemAdmin_WhenListingErasureRequests_ThenOutstandingOnesAreReturned()
    {
        // The request is seeded rather than made through the endpoint: one test authorizes as one
        // caller, and this one is about the queue rather than about how a row got into it.
        var person = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { Name = "Ada", EmailPrefix = "ada" });

        await using (var context = db.CreateContext())
        {
            // A targeted write, as the application makes it: a whole-row save ignores the column (#237).
            await context.Persons.Where(x => x.Id == person.Id)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(x => x.ErasureRequestedAt, DateTime.UtcNow.AddDays(-40))
                    .SetProperty(x => x.ErasureDueAt, DateTime.UtcNow.AddDays(-10))
                    .SetProperty(x => x.IsDeleted, true)
                    .SetProperty(x => x.DeletedAt, DateTime.UtcNow.AddDays(-40))
                    .SetProperty(x => x.DeletionKind, (int)DeletionKinds.SubjectRequested));
        }

        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        var response = await Gateway.GetAsync<PaginatedOutput<ErasureRequestOutput>>(
            "/api/auth/erasure-requests?pageNumber=1&pageSize=100");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var request = Assert.Single(
            response.Body?.Data ?? [], candidate => candidate.SubjectId == person.PublicId);

        // A deadline that has passed is what the queue exists to surface
        Assert.True(request.Overdue);
    }

    [FunctionalFact]
    public async Task GivenAScopeAdmin_WhenListingErasureRequests_ThenForbidden()
    {
        // Which of their scope's users asked to be erased is not something the request entitles
        // them to know
        Authorize(TestTokens.ForRole((int)Roles.ScopeAdmin));

        var response = await Gateway.GetAsync<PaginatedOutput<ErasureRequestOutput>>(
            "/api/auth/erasure-requests?pageNumber=1&pageSize=20");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenNoToken_WhenListingErasureRequests_ThenUnauthorized()
    {
        var response = await Gateway.GetAsync<PaginatedOutput<ErasureRequestOutput>>(
            "/api/auth/erasure-requests?pageNumber=1&pageSize=20");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenALiveSubscription_WhenTheHolderRequestsErasure_Then409()
    {
        // Given
        var account = await CustomerSeeds.AccountAsync(db);
        await using (var context = db.CreateContext())
        {
            await context.CustomerAccounts.Where(x => x.Id == account.Id)
                .ExecuteUpdateAsync(x => x.SetProperty(a => a.BillingSubscriptionId, $"sub_{Guid.NewGuid():N}"));
        }

        await CustomerSeeds.BilledScopeAsync(db, account);
        var holder = await CustomerSeeds.HolderAsync(db, account);
        Authorize(TestTokens.For(holder.PublicId, (int)Roles.ScopeAdmin));

        // When — even with a wrong password: the subscription is checked first, before the credential
        var response = await Gateway.PostAsync<DataOutput<RequestErasureCommandOutput?>>(
            "/api/auth/erasure-request", new { password = "wrong" });

        // Then
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains(CustomerAccountMessages.SubscriptionBlocksDeletion, response.Body!.Errors);
        var stored = await ReloadAsync(holder);
        Assert.False(stored.IsDeleted);
        Assert.Null(stored.ErasureRequestedAt);
    }
}
