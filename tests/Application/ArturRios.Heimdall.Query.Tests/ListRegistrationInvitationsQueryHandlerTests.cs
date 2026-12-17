using ArturRios.Data.Relational.Core.Entities;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Query.Handlers;
using ArturRios.Heimdall.Query.Input;
using ArturRios.Heimdall.Query.Input.Validation;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using Moq;
using Application = ArturRios.Heimdall.Domain.Entities.Application;

namespace ArturRios.Heimdall.Query.Tests;

// Unit tests for ListRegistrationInvitationsQueryHandler (UC-65, FR-RI-16): the target's rows only, newest first,
// each status's filter and the status shown agreeing with StatusAt's precedence, the sender shown only while
// there is one, AF-65a to AF-65c, and an empty page.
public class ListRegistrationInvitationsQueryHandlerTests
{
    private static readonly DateTime s_now = DateTime.UtcNow;

    private static Scope Scope(long id, bool isDeleted = false) => new()
    {
        Id = id,
        PublicId = Guid.NewGuid(),
        Name = $"scope-{id}",
        IsDeleted = isDeleted,
        RegistrationMode = RegistrationModes.InviteOnly
    };

    private static RegistrationInvitation Invitation(
        long id, long? scopeId, DateTime? createdAt = null, DateTime? expiresAt = null, DateTime? usedAt = null,
        DateTime? revokedAt = null, int failedAttempts = 0, Person? invitedBy = null) => new()
        {
            Id = id,
            PublicId = Guid.NewGuid(),
            ScopeId = scopeId,
            Email = $"invitee-{id}@test.local",
            CodeHash = $"hash-{id}",
            CreatedAt = createdAt ?? s_now.AddMinutes(-id),
            ExpiresAt = expiresAt ?? s_now.AddDays(1),
            UsedAt = usedAt,
            RevokedAt = revokedAt,
            FailedAttempts = failedAttempts,
            InvitedBy = invitedBy,
            InvitedByPersonId = invitedBy?.Id
        };

    private static async Task<AsyncFakeRepository<T, long>> RepositoryWith<T>(params T[] items) where T : Entity<long>
    {
        var repository = new AsyncFakeRepository<T, long>();

        foreach (var item in items)
        {
            await repository.CreateAsync(item);
        }

        return repository;
    }

    private static IScopeOwnershipChecker Ownership(bool allowed)
    {
        var checker = new Mock<IScopeOwnershipChecker>();
        checker
            .Setup(x => x.CheckAsync(It.IsAny<int>(), It.IsAny<Guid>(), It.IsAny<long>(), ScopeIntents.Read, It.IsAny<CancellationToken>()))
            .ReturnsAsync(allowed ? ScopeAccess.Allowed : ScopeAccess.Denied);

        return checker.Object;
    }

    private static ListRegistrationInvitationsQueryHandler Handler(
        AsyncFakeRepository<Scope, long> scopes, AsyncFakeRepository<RegistrationInvitation, long> invitations,
        bool ownershipAllowed = true, IApplicationActorChecker? applications = null) =>
        new(scopes, invitations, Ownership(ownershipAllowed),
            applications ?? new Mock<IApplicationActorChecker>(MockBehavior.Strict).Object,
            new ListRegistrationInvitationsQueryValidator());

    private static ListRegistrationInvitationsQuery Query(
        Scope? scope, RegistrationInvitationStatuses? status = null, int pageSize = 20) => new()
        {
            ScopeId = scope?.PublicId,
            Status = status,
            PageNumber = 1,
            PageSize = pageSize,
            ActingPersonId = Guid.NewGuid(),
            ActingRole = (int)Roles.ScopeAdmin
        };

    // One invitation of each status, newest first in the order they are returned by.
    private static RegistrationInvitation[] OneOfEach(long scopeId) =>
    [
        Invitation(1, scopeId, createdAt: s_now.AddMinutes(-1)),
        Invitation(2, scopeId, createdAt: s_now.AddMinutes(-2), usedAt: s_now.AddMinutes(-1)),
        Invitation(3, scopeId, createdAt: s_now.AddMinutes(-3), revokedAt: s_now.AddMinutes(-1)),
        Invitation(4, scopeId, createdAt: s_now.AddDays(-9), expiresAt: s_now.AddDays(-2)),
        Invitation(5, scopeId, createdAt: s_now.AddMinutes(-5), failedAttempts: RegistrationInvitation.MaxFailedAttempts)
    ];

    [UnitFact]
    public async Task GivenEachStatus_WhenListedWithThatFilter_ThenOnlyThoseReturnNewestFirst()
    {
        // Given one invitation of each status, plus a second pending, a second expired and one of another scope
        var scope = Scope(1);
        var other = Scope(2);
        var all = OneOfEach(scope.Id);
        var olderPending = Invitation(6, scope.Id, createdAt: s_now.AddMinutes(-60));
        var revokedAfterExpiry = Invitation(
            7, scope.Id, createdAt: s_now.AddDays(-10), expiresAt: s_now.AddDays(-5), revokedAt: s_now.AddDays(-1));
        var foreign = Invitation(8, other.Id, createdAt: s_now.AddSeconds(-1));
        var handler = Handler(
            await RepositoryWith(scope, other), await RepositoryWith([.. all, olderPending, revokedAfterExpiry, foreign]));

        var expected = new Dictionary<RegistrationInvitationStatuses, long[]>
        {
            [RegistrationInvitationStatuses.Pending] = [1, 6],
            [RegistrationInvitationStatuses.Used] = [2],
            [RegistrationInvitationStatuses.Revoked] = [3],
            // 7 ran out before it was revoked, so it lists as Expired, not Revoked
            [RegistrationInvitationStatuses.Expired] = [4, 7],
            [RegistrationInvitationStatuses.Exhausted] = [5]
        };

        foreach (var (status, ids) in expected)
        {
            // When
            var output = await handler.HandleAsync(Query(scope, status));

            // Then
            Assert.True(output.Success);
            Assert.Equal(ids.Length, output.TotalItems);
            Assert.All(output.Data!, item => Assert.Equal(status, item.Status));
            Assert.Equal(
                ids.Select(id => $"invitee-{id}@test.local"), output.Data!.Select(x => x.Email));
        }
    }

    [UnitFact]
    public async Task GivenNoFilter_WhenListed_ThenAllOfTheTargetsRowsAreReturnedNewestFirstWithTheirStatus()
    {
        // Given
        var scope = Scope(1);
        var other = Scope(2);
        var handler = Handler(
            await RepositoryWith(scope, other),
            await RepositoryWith([.. OneOfEach(scope.Id), Invitation(9, other.Id)]));

        // When
        var output = await handler.HandleAsync(Query(scope));

        // Then
        Assert.Equal(5, output.TotalItems);
        Assert.Equal(
            [
                RegistrationInvitationStatuses.Pending, RegistrationInvitationStatuses.Used,
                RegistrationInvitationStatuses.Revoked, RegistrationInvitationStatuses.Exhausted,
                RegistrationInvitationStatuses.Expired
            ],
            output.Data!.Select(x => x.Status));
    }

    [UnitFact]
    public async Task GivenAFilteredPage_WhenPaged_ThenPaginationCountsOnlyTheFilteredRows()
    {
        // Given three pending among many others
        var scope = Scope(1);
        var rows = new List<RegistrationInvitation>();

        for (var id = 1; id <= 3; id++)
        {
            rows.Add(Invitation(id, scope.Id, createdAt: s_now.AddMinutes(-id)));
        }

        for (var id = 4; id <= 12; id++)
        {
            rows.Add(Invitation(id, scope.Id, createdAt: s_now.AddSeconds(-id), usedAt: s_now));
        }

        var handler = Handler(await RepositoryWith(scope), await RepositoryWith([.. rows]));

        // When page size 2 is asked for pending
        var output = await handler.HandleAsync(Query(scope, RegistrationInvitationStatuses.Pending, pageSize: 2));

        // Then
        Assert.Equal(3, output.TotalItems);
        Assert.Equal(2, output.Data!.Count);
    }

    [UnitFact]
    public async Task GivenNoScope_WhenListed_ThenOnlyHeimdallsInvitationsAreReturned()
    {
        // Given
        var scope = Scope(1);
        var heimdall = Invitation(1, null);
        var handler = Handler(await RepositoryWith(scope), await RepositoryWith(heimdall, Invitation(2, scope.Id)));

        // When
        var output = await handler.HandleAsync(Query(null));

        // Then
        Assert.Equal(heimdall.PublicId, Assert.Single(output.Data!).Id);
    }

    [UnitFact]
    public async Task GivenASender_WhenListed_ThenTheirIdAndNameAreShownAndAbsentOnceRemoved()
    {
        // Given one invitation with a live sender and one whose sender was cleared
        var scope = Scope(1);
        var sender = new Person { Id = 1, PublicId = Guid.NewGuid(), Name = "Ada" };
        var sent = Invitation(1, scope.Id, createdAt: s_now.AddMinutes(-1), invitedBy: sender);
        var orphan = Invitation(2, scope.Id, createdAt: s_now.AddMinutes(-2));
        var handler = Handler(await RepositoryWith(scope), await RepositoryWith(sent, orphan));

        // When
        var output = await handler.HandleAsync(Query(scope));

        // Then
        var items = output.Data!.ToList();
        Assert.Equal(sender.PublicId, items[0].InvitedById);
        Assert.Equal("Ada", items[0].InvitedByName);
        Assert.Null(items[1].InvitedById);
        Assert.Null(items[1].InvitedByName);
    }

    [UnitFact]
    public async Task GivenAMissingOrDeletedScope_WhenListed_ThenScopeNotFound()
    {
        // Given
        var deleted = Scope(1, isDeleted: true);
        var handler = Handler(await RepositoryWith(deleted), await RepositoryWith<RegistrationInvitation>());

        // When
        var deletedOutput = await handler.HandleAsync(Query(deleted));
        var missingOutput = await handler.HandleAsync(Query(Scope(9)));

        // Then (AF-65a)
        Assert.Contains(ScopeMessages.ScopeNotFound, deletedOutput.Errors);
        Assert.Contains(ScopeMessages.ScopeNotFound, missingOutput.Errors);
    }

    [UnitFact]
    public async Task GivenANonOwner_WhenListed_ThenNotScopeOwner()
    {
        // Given
        var scope = Scope(1);
        var handler = Handler(await RepositoryWith(scope), await RepositoryWith(Invitation(1, scope.Id)), ownershipAllowed: false);

        // When
        var output = await handler.HandleAsync(Query(scope));

        // Then (AF-65b)
        Assert.Contains(ScopeMessages.NotScopeOwner, output.Errors);
    }

    [UnitFact]
    public async Task GivenAnUnknownStatusNumber_WhenListed_ThenMalformed()
    {
        // Given
        var scope = Scope(1);
        var handler = Handler(await RepositoryWith(scope), await RepositoryWith<RegistrationInvitation>());

        // When
        var output = await handler.HandleAsync(Query(scope, (RegistrationInvitationStatuses)99));

        // Then (AF-65c)
        Assert.Contains(RequestMessages.Malformed, output.Errors);
    }

    [UnitFact]
    public async Task GivenNoInvitation_WhenListed_ThenAnEmptyPage()
    {
        // Given
        var scope = Scope(1);
        var handler = Handler(await RepositoryWith(scope), await RepositoryWith<RegistrationInvitation>());

        // When
        var output = await handler.HandleAsync(Query(scope));

        // Then (AF-65d)
        Assert.True(output.Success);
        Assert.Empty(output.Data!);
    }

    [UnitFact]
    public async Task GivenACustomerInvitationWithAGrant_WhenListed_ThenItsKindPlanAndEndAreShown()
    {
        // Given — FR-RI-25
        var until = s_now.AddYears(1);
        var customer = new RegistrationInvitation
        {
            Id = 1,
            PublicId = Guid.NewGuid(),
            Kind = RegistrationInvitationKinds.Customer,
            Email = "customer@test.local",
            CodeHash = "hash-1",
            CreatedAt = s_now.AddMinutes(-1),
            ExpiresAt = s_now.AddDays(1),
            ComplimentaryPlanId = Plan.GrowthId,
            ComplimentaryPlan = new Plan { Id = Plan.GrowthId, Code = "growth", Name = "Growth" },
            ComplimentaryUntil = until
        };
        var admin = Invitation(2, null);
        var handler = Handler(await RepositoryWith<Scope>(), await RepositoryWith(customer, admin));

        // When
        var output = await handler.HandleAsync(Query(null));

        // Then
        var listed = output.Data!.ToList();
        Assert.Equal(RegistrationInvitationKinds.Customer, listed[0].Kind);
        Assert.Equal("growth", listed[0].ComplimentaryPlan);
        Assert.Equal(until, listed[0].ComplimentaryUntil);
        Assert.Equal(RegistrationInvitationKinds.SystemAdmin, listed[1].Kind);
        Assert.Null(listed[1].ComplimentaryPlan);
    }

    // FR-AP-18, FR-RI-26: an application lists only the invitations it sent; owners see which application sent what.

    private static readonly ApplicationTokenPrincipal s_token =
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow.AddMinutes(10));

    private static Application SendingApplication(Scope scope) => new()
    {
        Id = 42,
        PublicId = s_token.ApplicationId,
        Name = "Moneta",
        ScopeId = scope.Id,
        Scope = scope
    };

    private static IApplicationActorChecker Gate(Scope scope, ApplicationActorAccess access)
    {
        var checker = new Mock<IApplicationActorChecker>();
        checker
            .Setup(c => c.CheckInvitationsAsync(s_token, scope.PublicId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApplicationActorCheck(access, access == ApplicationActorAccess.Allowed
                ? new LiveApplication(42, s_token.ApplicationId, "Moneta", scope.Id, scope.PublicId,
                    s_token.CredentialId, true)
                : null));
        return checker.Object;
    }

    private static RegistrationInvitation SentBy(RegistrationInvitation invitation, Application application,
        RegistrationInvitationDeliveries delivery = RegistrationInvitationDeliveries.Email) => new()
        {
            Delivery = delivery,
            Id = invitation.Id,
            PublicId = invitation.PublicId,
            ScopeId = invitation.ScopeId,
            Email = invitation.Email,
            CodeHash = invitation.CodeHash,
            CreatedAt = invitation.CreatedAt,
            ExpiresAt = invitation.ExpiresAt,
            InvitedByApplicationId = application.Id,
            InvitedByApplication = application
        };

    [UnitFact]
    public async Task GivenInvitationsFromAPersonAndTheApplication_WhenTheApplicationLists_ThenOnlyItsOwn()
    {
        // Given
        var scope = Scope(1);
        var application = SendingApplication(scope);
        var owner = new Person { Id = 9, PublicId = Guid.NewGuid(), Name = "Owner" };
        var its = SentBy(Invitation(1, scope.Id), application);
        var persons = Invitation(2, scope.Id, invitedBy: owner);
        var handler = Handler(await RepositoryWith(scope), await RepositoryWith(its, persons),
            applications: Gate(scope, ApplicationActorAccess.Allowed));
        var query = Query(scope);
        query.ActingApplication = s_token;

        // When
        var output = await handler.HandleAsync(query);

        // Then
        Assert.True(output.Success);
        var listed = Assert.Single(output.Data!);
        Assert.Equal(its.PublicId, listed.Id);
        Assert.Equal(s_token.ApplicationId, listed.InvitedByApplicationId);
        Assert.Equal("Moneta", listed.InvitedByApplicationName);
    }

    [UnitFact]
    public async Task GivenAnApplicationsInvitation_WhenAnOwnerLists_ThenTheApplicationIsNamedAndNoPerson()
    {
        // Given
        var scope = Scope(1);
        var its = SentBy(Invitation(1, scope.Id), SendingApplication(scope));
        var handler = Handler(await RepositoryWith(scope), await RepositoryWith(its));

        // When a person lists the scope's invitations
        var output = await handler.HandleAsync(Query(scope));

        // Then
        var listed = Assert.Single(output.Data!);
        Assert.Equal(s_token.ApplicationId, listed.InvitedByApplicationId);
        Assert.Equal("Moneta", listed.InvitedByApplicationName);
        Assert.Null(listed.InvitedById);
        Assert.Null(listed.InvitedByName);
    }

    [UnitTheory]
    [InlineData(ApplicationActorAccess.Forbidden)]
    [InlineData(ApplicationActorAccess.NotAccepted)]
    public async Task GivenAnApplicationTheGateRefuses_WhenListing_ThenRefused(ApplicationActorAccess access)
    {
        // Given
        var scope = Scope(1);
        var handler = Handler(await RepositoryWith(scope), await RepositoryWith(Invitation(1, scope.Id)),
            applications: Gate(scope, access));
        var query = Query(scope);
        query.ActingApplication = s_token;

        // When
        var output = await handler.HandleAsync(query);

        // Then
        Assert.False(output.Success);
        Assert.Contains(
            access == ApplicationActorAccess.Forbidden
                ? RegistrationInvitationMessages.ApplicationMayNotInvite
                : ApplicationTokenMessages.TokenNotAccepted,
            output.Errors);
    }

    [UnitFact]
    public async Task GivenACallerInvitation_WhenListing_ThenItShowsDeliveryCaller()
    {
        // Given
        var scope = Scope(1);
        var application = SendingApplication(scope);
        var caller = SentBy(Invitation(1, scope.Id), application, RegistrationInvitationDeliveries.Caller);
        var mailed = Invitation(2, scope.Id);
        var handler = Handler(await RepositoryWith(scope), await RepositoryWith(caller, mailed));

        // When
        var output = await handler.HandleAsync(Query(scope));

        // Then
        var listed = output.Data!.ToDictionary(invitation => invitation.Id, invitation => invitation.Delivery);
        Assert.Equal(RegistrationInvitationDeliveries.Caller, listed[caller.PublicId]);
        Assert.Equal(RegistrationInvitationDeliveries.Email, listed[mailed.PublicId]);
    }
}
