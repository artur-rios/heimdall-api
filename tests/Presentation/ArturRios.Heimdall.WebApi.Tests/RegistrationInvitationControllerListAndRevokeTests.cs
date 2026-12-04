using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Configuration.Enums;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Output;
using ArturRios.Util.Http;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for GET and DELETE /api/scopes/{id}/registration-invitations[/{invitationId}] and the
// /api/system routes (UC-65, UC-66, FR-RI-16, FR-RI-17): each status's filter in SQL with pagination counting only
// the filtered rows, no code or digest on the wire, the sender shown while there is one, a revocation's row and
// audit entry, the 404 for another target's invitation, the three 409 reasons, and the role gates. Orderings are
// asserted on the seeded rows only, since Heimdall's invitations are shared with other classes.
[Collection(nameof(FunctionalCollection))]
public class RegistrationInvitationControllerListAndRevokeTests(PostgresFixture db)
    : WebApiTest<Program>(EnvironmentType.Local)
{
    private const string HeimdallRoute = "/api/system/registration-invitations";

    private static string ScopeRoute(Guid scopeId) => $"/api/scopes/{scopeId}/registration-invitations";

    private async Task<RegistrationInvitation> SeedAsync(
        Scope? scope, DateTime? createdAt = null, DateTime? expiresAt = null, DateTime? usedAt = null,
        DateTime? revokedAt = null, int failedAttempts = 0, Person? invitedBy = null)
    {
        var created = createdAt ?? DateTime.UtcNow.AddMinutes(-1);
        await using var context = db.CreateContext();
        var invitation = new RegistrationInvitation
        {
            ScopeId = scope?.Id,
            Kind = scope?.Id is null ? RegistrationInvitationKinds.SystemAdmin : RegistrationInvitationKinds.ScopeUser,
            Email = $"invitee-{Guid.NewGuid():N}@test.local",
            CodeHash = InvitationCode.New().Hash,
            InvitedByPersonId = invitedBy?.Id,
            CreatedAt = created,
            ExpiresAt = expiresAt ?? created.AddDays(7),
            UsedAt = usedAt,
            RevokedAt = revokedAt,
            FailedAttempts = failedAttempts
        };
        context.RegistrationInvitations.Add(invitation);
        await context.SaveChangesAsync();
        return invitation;
    }

    private async Task<RegistrationInvitation> StoredAsync(Guid publicId)
    {
        await using var context = db.CreateContext();
        return await context.RegistrationInvitations.AsNoTracking().SingleAsync(x => x.PublicId == publicId);
    }

    private Task<HttpOutput<PaginatedOutput<RegistrationInvitationOutput>?>> ListAsync(string route, string query = "") =>
        Gateway.GetAsync<PaginatedOutput<RegistrationInvitationOutput>>($"{route}?pageNumber=1&pageSize=100{query}");

    private Task<HttpOutput<DataOutput<RevokeRegistrationInvitationCommandOutput?>?>> RevokeAsync(
        string route, Guid invitationId) =>
        Gateway.DeleteAsync<DataOutput<RevokeRegistrationInvitationCommandOutput?>>($"{route}/{invitationId}");

    [FunctionalFact]
    public async Task GivenEachStatus_WhenListedWithThatFilter_ThenOnlyThoseReturnNewestFirst()
    {
        // Given one invitation of each status, a second pending, one revoked after it expired, and another scope's
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var other = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var now = DateTime.UtcNow;
        var pending = await SeedAsync(scope, createdAt: now.AddMinutes(-1));
        var used = await SeedAsync(scope, createdAt: now.AddMinutes(-2), usedAt: now.AddMinutes(-1));
        var revoked = await SeedAsync(scope, createdAt: now.AddMinutes(-3), revokedAt: now.AddMinutes(-1));
        var expired = await SeedAsync(scope, createdAt: now.AddDays(-9), expiresAt: now.AddDays(-2));
        var exhausted = await SeedAsync(scope, createdAt: now.AddMinutes(-5), failedAttempts: 5);
        var olderPending = await SeedAsync(scope, createdAt: now.AddMinutes(-60));
        var revokedAfterExpiry = await SeedAsync(
            scope, createdAt: now.AddDays(-10), expiresAt: now.AddDays(-5), revokedAt: now.AddDays(-1));
        await SeedAsync(other, createdAt: now);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        var expected = new Dictionary<string, RegistrationInvitation[]>
        {
            ["Pending"] = [pending, olderPending],
            ["Used"] = [used],
            ["Revoked"] = [revoked],
            ["Expired"] = [expired, revokedAfterExpiry],
            ["Exhausted"] = [exhausted]
        };

        foreach (var (status, rows) in expected)
        {
            // When
            var response = await ListAsync(ScopeRoute(scope.PublicId), $"&status={status}");

            // Then
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(rows.Select(x => x.PublicId), response.Body!.Data!.Select(x => x.Id));
            Assert.All(response.Body.Data!, item => Assert.Equal(Enum.Parse<RegistrationInvitationStatuses>(status), item.Status));
        }

        // And with no filter, every one of the scope's, each with its own status
        var all = await ListAsync(ScopeRoute(scope.PublicId));
        Assert.Equal(7, all.Body!.Data!.Count());
        RegistrationInvitation[] newestFirst = [pending, used, revoked, exhausted, olderPending, expired, revokedAfterExpiry];
        Assert.Equal(
            newestFirst.Select(x => x.PublicId),
            all.Body.Data!.Select(x => x.Id));
        RegistrationInvitationStatuses[] statuses =
        [
                RegistrationInvitationStatuses.Pending, RegistrationInvitationStatuses.Used,
                RegistrationInvitationStatuses.Revoked, RegistrationInvitationStatuses.Exhausted,
                RegistrationInvitationStatuses.Pending, RegistrationInvitationStatuses.Expired,
                RegistrationInvitationStatuses.Expired
        ];
        Assert.Equal(statuses, all.Body.Data!.Select(x => x.Status));
    }

    [FunctionalFact]
    public async Task GivenAFilter_WhenPaged_ThenThePageIsCutAfterTheFilter()
    {
        // Given two pending among many used, the pending ones the oldest
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var now = DateTime.UtcNow;
        var oldest = await SeedAsync(scope, createdAt: now.AddHours(-3));
        var second = await SeedAsync(scope, createdAt: now.AddHours(-2));

        for (var i = 1; i <= 4; i++)
        {
            await SeedAsync(scope, createdAt: now.AddMinutes(-i), usedAt: now);
        }

        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When asking for the first page of one pending invitation
        var response = await Gateway.GetAsync<PaginatedOutput<RegistrationInvitationOutput>>(
            $"{ScopeRoute(scope.PublicId)}?pageNumber=1&pageSize=1&status=Pending");

        // Then the page is the newest pending one and the total counts only the pending
        Assert.Equal(second.PublicId, Assert.Single(response.Body!.Data!).Id);
        Assert.Equal(2, response.Body.TotalItems);
        Assert.NotEqual(oldest.PublicId, second.PublicId);
    }

    [FunctionalFact]
    public async Task GivenAnInvitation_WhenListed_ThenItsFieldsAndSenderAreShownAndNoCodeOrDigest()
    {
        // Given one with a sender
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var sender = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "sender", Owns = [scope] });
        var invitation = await SeedAsync(scope, invitedBy: sender);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await Gateway.Client.GetAsync($"{ScopeRoute(scope.PublicId)}?pageNumber=1&pageSize=20");

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        var item = document.RootElement.GetProperty("data")[0];
        Assert.Equal(invitation.PublicId, item.GetProperty("id").GetGuid());
        Assert.Equal(invitation.Email, item.GetProperty("email").GetString());
        Assert.Equal("Pending", item.GetProperty("status").GetString());
        Assert.Equal(sender.PublicId, item.GetProperty("invitedById").GetGuid());
        Assert.Equal(sender.Name, item.GetProperty("invitedByName").GetString());
        Assert.DoesNotContain(invitation.CodeHash, body);
        Assert.DoesNotContain("codeHash", body, StringComparison.OrdinalIgnoreCase);
    }

    [FunctionalFact]
    public async Task GivenOwningScopeAdminAndOthers_WhenListing_ThenOnlyTheOwnerAndSystemAdminAreAdmitted()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var other = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var owner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "owner", Owns = [scope] });
        var stranger = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "stranger", Owns = [other] });
        await SeedAsync(scope);

        // When / Then the owner may read it
        Authorize(TestTokens.For(owner.PublicId, (int)Roles.ScopeAdmin));
        Assert.Equal(HttpStatusCode.OK, (await ListAsync(ScopeRoute(scope.PublicId))).StatusCode);

        // And another scope's owner may not (AF-65b)
        Authorize(TestTokens.For(stranger.PublicId, (int)Roles.ScopeAdmin));
        var forbidden = await ListAsync(ScopeRoute(scope.PublicId));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Contains(ScopeMessages.NotScopeOwner, forbidden.Body!.Errors);

        // And a User may not
        Authorize(TestTokens.ForRole((int)Roles.User));
        Assert.Equal(HttpStatusCode.Forbidden, (await ListAsync(ScopeRoute(scope.PublicId))).StatusCode);

        // And a Scope Admin may not read Heimdall's
        Authorize(TestTokens.For(owner.PublicId, (int)Roles.ScopeAdmin));
        Assert.Equal(HttpStatusCode.Forbidden, (await ListAsync(HeimdallRoute)).StatusCode);
    }

    [FunctionalFact]
    public async Task GivenAnUnknownScopeAnAnonymousCallerAndABadStatus_WhenListing_ThenNotFoundUnauthorizedAndMalformed()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });

        // When / Then (anonymous)
        Assert.Equal(HttpStatusCode.Unauthorized, (await ListAsync(ScopeRoute(scope.PublicId))).StatusCode);

        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // AF-65a
        var missing = await ListAsync(ScopeRoute(Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains(ScopeMessages.ScopeNotFound, missing.Body!.Errors);

        // AF-65c
        var badStatus = await ListAsync(ScopeRoute(scope.PublicId), "&status=Bogus");
        Assert.Equal(HttpStatusCode.BadRequest, badStatus.StatusCode);
        var badNumber = await ListAsync(ScopeRoute(scope.PublicId), "&status=99");
        Assert.Equal(HttpStatusCode.BadRequest, badNumber.StatusCode);
        Assert.Contains(RequestMessages.Malformed, badNumber.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenHeimdallInvitations_WhenASystemAdminLists_ThenTheyAreHeimdallsAndNotAScopes()
    {
        // Given a Heimdall invitation and a scope's
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var heimdalls = await SeedAsync(null);
        var scopes = await SeedAsync(scope);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await ListAsync(HeimdallRoute);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var ids = response.Body!.Data!.Select(x => x.Id).ToList();
        Assert.Contains(heimdalls.PublicId, ids);
        Assert.DoesNotContain(scopes.PublicId, ids);
    }

    [FunctionalFact]
    public async Task GivenAnOpenInvitation_WhenRevoked_ThenOkTheRowIsRevokedAndTheAuditEntryTargetsIt()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var admin = await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = "admin" });
        var invitation = await SeedAsync(scope);
        Authorize(TestTokens.For(admin.PublicId, (int)Roles.SystemAdmin));

        // When
        var response = await RevokeAsync(ScopeRoute(scope.PublicId), invitation.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(RegistrationInvitationMessages.InvitationRevoked, response.Body!.Messages);
        Assert.Equal(invitation.PublicId, response.Body.Data!.Id);
        Assert.NotNull((await StoredAsync(invitation.PublicId)).RevokedAt);

        await using var context = db.CreateContext();
        Assert.Contains(
            await context.AuditLogs.AsNoTracking()
                .Where(x => x.ActorPersonId == admin.PublicId && x.Succeeded)
                .Select(x => new { x.Action, x.TargetId })
                .ToListAsync(),
            x => x.Action == nameof(RevokeRegistrationInvitationCommand) && x.TargetId == invitation.PublicId);

        // And it now lists as revoked and a second revocation says so
        var listed = await ListAsync(ScopeRoute(scope.PublicId), "&status=Revoked");
        Assert.Equal(invitation.PublicId, Assert.Single(listed.Body!.Data!).Id);
        var again = await RevokeAsync(ScopeRoute(scope.PublicId), invitation.PublicId);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Contains(RegistrationInvitationMessages.InvitationAlreadyRevoked, again.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenAHeimdallInvitation_WhenRevokedByASystemAdmin_ThenOkAndAScopeRouteCannotReachIt()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var invitation = await SeedAsync(null);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When the scope's route is tried first
        var viaScope = await RevokeAsync(ScopeRoute(scope.PublicId), invitation.PublicId);

        // Then it is not found there and untouched
        Assert.Equal(HttpStatusCode.NotFound, viaScope.StatusCode);
        Assert.Null((await StoredAsync(invitation.PublicId)).RevokedAt);

        // And the Heimdall route revokes it
        var response = await RevokeAsync(HeimdallRoute, invitation.PublicId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull((await StoredAsync(invitation.PublicId)).RevokedAt);
    }

    [FunctionalFact]
    public async Task GivenAnotherScopesInvitation_WhenRevoked_ThenNotFoundAndNothingChanges()
    {
        // Given an owner of one scope and an invitation of another
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var other = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var owner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "owner", Owns = [scope] });
        var theirs = await SeedAsync(other);
        Authorize(TestTokens.For(owner.PublicId, (int)Roles.ScopeAdmin));

        // When
        var response = await RevokeAsync(ScopeRoute(scope.PublicId), theirs.PublicId);
        var unknown = await RevokeAsync(ScopeRoute(scope.PublicId), Guid.NewGuid());

        // Then (AF-66c) alike
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Contains(RegistrationInvitationMessages.InvitationNotFound, response.Body!.Errors);
        Assert.Null((await StoredAsync(theirs.PublicId)).RevokedAt);
    }

    [FunctionalFact]
    public async Task GivenInvitationsThatAreNotOpen_WhenRevoked_ThenConflictSayingWhy()
    {
        // Given a used, a revoked, an expired, a revoked-after-expiry and an exhausted invitation
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var now = DateTime.UtcNow;
        var used = await SeedAsync(scope, usedAt: now.AddMinutes(-1));
        var revoked = await SeedAsync(scope, revokedAt: now.AddMinutes(-1));
        var expired = await SeedAsync(scope, createdAt: now.AddDays(-9), expiresAt: now.AddDays(-2));
        var revokedAfterExpiry = await SeedAsync(
            scope, createdAt: now.AddDays(-10), expiresAt: now.AddDays(-5), revokedAt: now.AddDays(-1));
        var exhausted = await SeedAsync(scope, failedAttempts: 5);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        var expectations = new (RegistrationInvitation Row, string Message)[]
        {
            (used, RegistrationInvitationMessages.InvitationAlreadyUsed),
            (revoked, RegistrationInvitationMessages.InvitationAlreadyRevoked),
            (expired, RegistrationInvitationMessages.InvitationAlreadyExpired),
            (revokedAfterExpiry, RegistrationInvitationMessages.InvitationAlreadyExpired),
            (exhausted, RegistrationInvitationMessages.InvitationAlreadyExpired)
        };

        foreach (var (row, message) in expectations)
        {
            // When
            var response = await RevokeAsync(ScopeRoute(scope.PublicId), row.PublicId);

            // Then (AF-66d to AF-66f)
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal(message, Assert.Single(response.Body!.Errors));
            var stored = await StoredAsync(row.PublicId);
            Assert.Equal(row.RevokedAt is null, stored.RevokedAt is null);

            if (row.RevokedAt is { } seeded)
            {
                Assert.True(Math.Abs((stored.RevokedAt!.Value - seeded).TotalMilliseconds) < 1);
            }
        }
    }

    [FunctionalFact]
    public async Task GivenOtherCallers_WhenRevoking_ThenForbiddenOrUnauthorizedAndNothingChanges()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var other = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var stranger = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "stranger", Owns = [other] });
        var invitation = await SeedAsync(scope);
        var heimdalls = await SeedAsync(null);

        // When / Then anonymous
        Assert.Equal(HttpStatusCode.Unauthorized, (await RevokeAsync(ScopeRoute(scope.PublicId), invitation.PublicId)).StatusCode);

        // A User
        Authorize(TestTokens.ForRole((int)Roles.User));
        Assert.Equal(HttpStatusCode.Forbidden, (await RevokeAsync(ScopeRoute(scope.PublicId), invitation.PublicId)).StatusCode);

        // Another scope's owner (AF-66b)
        Authorize(TestTokens.For(stranger.PublicId, (int)Roles.ScopeAdmin));
        var forbidden = await RevokeAsync(ScopeRoute(scope.PublicId), invitation.PublicId);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Contains(ScopeMessages.NotScopeOwner, forbidden.Body!.Errors);

        // A Scope Admin on Heimdall's route
        Assert.Equal(HttpStatusCode.Forbidden, (await RevokeAsync(HeimdallRoute, heimdalls.PublicId)).StatusCode);

        Assert.Null((await StoredAsync(invitation.PublicId)).RevokedAt);
        Assert.Null((await StoredAsync(heimdalls.PublicId)).RevokedAt);

        // And a missing scope (AF-66a)
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));
        var missing = await RevokeAsync(ScopeRoute(Guid.NewGuid()), invitation.PublicId);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains(ScopeMessages.ScopeNotFound, missing.Body!.Errors);
    }
}
