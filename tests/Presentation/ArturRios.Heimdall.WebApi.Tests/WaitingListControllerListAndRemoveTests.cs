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
using ArturRios.Util.Http;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for GET /api/waiting-list and DELETE /api/waiting-list/{entryId} (UC-72, UC-73, FR-WL-06,
// FR-WL-07): confirmed entries by default and unconfirmed with confirmed=false, oldest first, no token digest on
// the wire; a removal deletes and audits; an unknown id is 404; and only a System Admin is let in. Orderings are
// asserted on the seeded rows only, since the table is shared with other classes.
[Collection(nameof(FunctionalCollection))]
public class WaitingListControllerListAndRemoveTests(PostgresFixture db) : WebApiTest<Program>(EnvironmentType.Local)
{
    private const string Route = "/api/waiting-list";

    private async Task<WaitingListEntry> SeedAsync(DateTime createdAt, DateTime? confirmedAt, DateTime? invitedAt = null)
    {
        await using var context = db.CreateContext();
        var entry = new WaitingListEntry
        {
            Email = $"waiting-{Guid.NewGuid():N}@test.local",
            ConfirmationTokenHash = SingleUseTokenHash.Of(SingleUseToken.New()),
            CreatedAt = createdAt,
            LastEmailSentAt = createdAt,
            ConfirmedAt = confirmedAt,
            InvitedAt = invitedAt,
            PrivacyNoticeVersion = LegalBasisRecorder.CurrentPrivacyNoticeVersion
        };
        context.WaitingListEntries.Add(entry);
        await context.SaveChangesAsync();
        return entry;
    }

    private Task<HttpOutput<PaginatedOutput<WaitingListEntryOutput>?>> ListAsync(string query = "") =>
        Gateway.GetAsync<PaginatedOutput<WaitingListEntryOutput>>($"{Route}?pageNumber=1&pageSize=100{query}");

    private Task<HttpOutput<DataOutput<WaitingListEntryCommandOutput?>?>> RemoveAsync(Guid entryId) =>
        Gateway.DeleteAsync<DataOutput<WaitingListEntryCommandOutput?>>($"{Route}/{entryId}");

    private void AsSystemAdmin() => Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

    [FunctionalFact]
    public async Task GivenConfirmedAndUnconfirmedEntries_WhenListedByDefault_ThenOnlyConfirmedOldestFirst()
    {
        // Given
        var now = DateTime.UtcNow;
        var newer = await SeedAsync(now.AddDays(-1), now.AddHours(-1));
        var older = await SeedAsync(now.AddDays(-3), now.AddDays(-2));
        var unconfirmed = await SeedAsync(now.AddDays(-4), null);
        AsSystemAdmin();

        // When
        var response = await ListAsync();

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var ids = response.Body!.Data!.Select(x => x.Id).ToList();
        Assert.DoesNotContain(unconfirmed.PublicId, ids);
        Assert.True(ids.IndexOf(older.PublicId) < ids.IndexOf(newer.PublicId));
        Assert.True(ids.IndexOf(older.PublicId) >= 0);
        var listed = response.Body.Data!.Single(x => x.Id == older.PublicId);
        Assert.Equal(older.Email, listed.Email);
        Assert.Equal(older.CreatedAt, listed.JoinedAt, TimeSpan.FromMilliseconds(1));
        Assert.Equal(older.ConfirmedAt!.Value, listed.ConfirmedAt!.Value, TimeSpan.FromMilliseconds(1));
    }

    [FunctionalFact]
    public async Task GivenConfirmedFalse_WhenListed_ThenOnlyUnconfirmed()
    {
        // Given
        var now = DateTime.UtcNow;
        var confirmed = await SeedAsync(now.AddDays(-1), now.AddHours(-1));
        var unconfirmed = await SeedAsync(now.AddDays(-1), null);
        AsSystemAdmin();

        // When
        var response = await ListAsync("&confirmed=false");

        // Then
        var ids = response.Body!.Data!.Select(x => x.Id).ToList();
        Assert.Contains(unconfirmed.PublicId, ids);
        Assert.DoesNotContain(confirmed.PublicId, ids);
        Assert.All(response.Body.Data!, x => Assert.Null(x.ConfirmedAt));
    }

    [FunctionalFact]
    public async Task GivenInvitedAndUninvitedEntries_WhenListedWithInvitedFalse_ThenOnlyUninvited()
    {
        // Given two confirmed entries long ago, one already invited to become a customer (UC-72)
        var now = DateTime.UtcNow;
        var invited = await SeedAsync(now.AddDays(-900), now.AddDays(-899), now.AddDays(-1));
        var uninvited = await SeedAsync(now.AddDays(-900), now.AddDays(-899));
        AsSystemAdmin();

        // When
        var response = await ListAsync("&invited=false");
        var invitedOnly = await ListAsync("&invited=true");

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var ids = response.Body!.Data!.Select(x => x.Id).ToList();
        Assert.Contains(uninvited.PublicId, ids);
        Assert.DoesNotContain(invited.PublicId, ids);
        Assert.All(response.Body.Data!, x => Assert.Null(x.InvitedAt));
        Assert.All(invitedOnly.Body!.Data!, x => Assert.NotNull(x.InvitedAt));
    }

    [FunctionalFact]
    public async Task GivenAnInvitedEntry_WhenListed_ThenItsInvitedAtIsShown()
    {
        // Given
        var now = DateTime.UtcNow;
        var invited = await SeedAsync(now.AddDays(-900), now.AddDays(-899), now.AddHours(-2));
        AsSystemAdmin();

        // When
        var response = await ListAsync();

        // Then
        var listed = response.Body!.Data!.Single(x => x.Id == invited.PublicId);
        Assert.Equal(invited.InvitedAt!.Value, listed.InvitedAt!.Value, TimeSpan.FromMilliseconds(1));
    }

    [FunctionalFact]
    public async Task GivenAnEntry_WhenListed_ThenNoTokenHashOnTheWire()
    {
        // Given
        var entry = await SeedAsync(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow);
        AsSystemAdmin();

        // When
        var response = await Gateway.Client.GetAsync($"{Route}?pageNumber=1&pageSize=100");
        var body = await response.Content.ReadAsStringAsync();

        // Then
        Assert.Contains(entry.PublicId.ToString(), body);
        Assert.DoesNotContain(entry.ConfirmationTokenHash, body);
        Assert.DoesNotContain("confirmationToken", body, StringComparison.OrdinalIgnoreCase);
    }

    [FunctionalFact]
    public async Task GivenAnEntry_WhenRemoved_Then200AndGoneAndAudited()
    {
        // Given
        var entry = await SeedAsync(DateTime.UtcNow.AddDays(-1), null);
        AsSystemAdmin();

        // When
        var response = await RemoveAsync(entry.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([WaitingListMessages.EntryRemoved], response.Body!.Messages);
        await using var context = db.CreateContext();
        Assert.False(await context.WaitingListEntries.AnyAsync(x => x.PublicId == entry.PublicId));
        Assert.True(await context.AuditLogs.AnyAsync(x =>
            x.Action == nameof(RemoveWaitingListEntryCommand) && x.TargetId == entry.PublicId && x.Succeeded));
    }

    [FunctionalFact]
    public async Task GivenAnUnknownId_WhenRemoved_Then404()
    {
        // Given
        AsSystemAdmin();

        // When
        var response = await RemoveAsync(Guid.NewGuid());

        // Then
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal([WaitingListMessages.EntryNotFound], response.Body!.Errors);
    }

    [FunctionalTheory]
    [InlineData(Roles.ScopeAdmin)]
    [InlineData(Roles.User)]
    public async Task GivenAScopeAdminOrUser_WhenListingOrRemoving_Then403(Roles role)
    {
        // Given
        var entry = await SeedAsync(DateTime.UtcNow.AddDays(-1), null);
        Authorize(TestTokens.ForRole((int)role));

        // When
        var list = await ListAsync();
        var remove = await RemoveAsync(entry.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, remove.StatusCode);
        await using var context = db.CreateContext();
        Assert.True(await context.WaitingListEntries.AnyAsync(x => x.PublicId == entry.PublicId));
    }

    [FunctionalFact]
    public async Task GivenNoToken_WhenListing_Then401()
    {
        // When
        var response = await ListAsync();

        // Then
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenNoToken_WhenRemoving_Then401AndTheEntryStays()
    {
        // Given
        var entry = await SeedAsync(DateTime.UtcNow.AddDays(-1), null);

        // When
        var response = await RemoveAsync(entry.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await using var context = db.CreateContext();
        Assert.True(await context.WaitingListEntries.AnyAsync(x => x.PublicId == entry.PublicId));
    }
}
