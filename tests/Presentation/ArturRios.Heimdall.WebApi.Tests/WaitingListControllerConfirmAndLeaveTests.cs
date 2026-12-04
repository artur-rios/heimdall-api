using System.Net;
using System.Net.Http.Json;
using ArturRios.Configuration.Enums;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Output;
using ArturRios.Util.Http;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for POST /api/waiting-list/confirm and /leave (UC-71, FR-WL-04, FR-WL-05): confirming sets the
// first ConfirmedAt and keeps it; leaving deletes the entry, confirmed or not; an unknown, replaced or spent token
// answers one 400; and each write is audited with the entry as target.
[Collection(nameof(FunctionalCollection))]
public class WaitingListControllerConfirmAndLeaveTests(PostgresFixture db) : WebApiTest<Program>(EnvironmentType.Local)
{
    private const string ConfirmRoute = "/api/waiting-list/confirm";
    private const string LeaveRoute = "/api/waiting-list/leave";

    private static string Address() => $"waiting-{Guid.NewGuid():N}@test.local";

    private async Task<(WaitingListEntry Entry, string Token)> SeedAsync(DateTime? confirmedAt = null)
    {
        var token = SingleUseToken.New();
        await using var context = db.CreateContext();
        var entry = new WaitingListEntry
        {
            Email = Address(),
            ConfirmationTokenHash = SingleUseTokenHash.Of(token),
            CreatedAt = DateTime.UtcNow.AddMinutes(-5),
            LastEmailSentAt = DateTime.UtcNow.AddMinutes(-5),
            ConfirmedAt = confirmedAt,
            PrivacyNoticeVersion = LegalBasisRecorder.CurrentPrivacyNoticeVersion
        };
        context.WaitingListEntries.Add(entry);
        await context.SaveChangesAsync();
        return (entry, token);
    }

    private async Task<WaitingListEntry?> StoredAsync(Guid publicId)
    {
        await using var context = db.CreateContext();
        return await context.WaitingListEntries.AsNoTracking().SingleOrDefaultAsync(x => x.PublicId == publicId);
    }

    private async Task<bool> AuditedAsync(string action, Guid target)
    {
        await using var context = db.CreateContext();
        return await context.AuditLogs.AsNoTracking().AnyAsync(x => x.Action == action && x.TargetId == target && x.Succeeded);
    }

    private Task<HttpOutput<DataOutput<WaitingListLinkCommandOutput?>?>> PostAsync(string route, string? token) =>
        Gateway.PostAsync<DataOutput<WaitingListLinkCommandOutput?>>(route, new { token });

    [FunctionalFact]
    public async Task GivenAnUnconfirmedEntry_WhenConfirmed_Then200AndConfirmedAtSetAndAudited()
    {
        // Given
        var (entry, token) = await SeedAsync();

        // When
        var response = await PostAsync(ConfirmRoute, token);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([WaitingListMessages.Confirmed], response.Body!.Messages);
        Assert.NotNull((await StoredAsync(entry.PublicId))!.ConfirmedAt);
        Assert.True(await AuditedAsync(nameof(ConfirmWaitingListEntryCommand), entry.PublicId));
    }

    [FunctionalTheory]
    [InlineData(ConfirmRoute)]
    [InlineData(LeaveRoute)]
    public async Task GivenAnEntry_WhenConfirmedOrLeft_ThenTheAnswerDoesNotNameIt(string route)
    {
        // Given — the caller is anonymous: the token is all they hold, and the entry's identifier is the System
        // Admins' handle on it (UC-73), kept for the audit trail only
        var (entry, token) = await SeedAsync();

        // When
        using var response = await Gateway.Client.PostAsJsonAsync(route, new { token });
        var body = await response.Content.ReadAsStringAsync();

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(entry.PublicId.ToString(), body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"id\"", body, StringComparison.OrdinalIgnoreCase);
    }

    [FunctionalFact]
    public async Task GivenAConfirmedEntry_WhenConfirmedAgain_Then200AndConfirmedAtUnchanged()
    {
        // Given
        var confirmedAt = DateTime.UtcNow.AddDays(-1);
        var (entry, token) = await SeedAsync(confirmedAt);

        // When
        var response = await PostAsync(ConfirmRoute, token);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(confirmedAt, (await StoredAsync(entry.PublicId))!.ConfirmedAt!.Value, TimeSpan.FromMilliseconds(1));
    }

    [FunctionalTheory]
    [InlineData(ConfirmRoute)]
    [InlineData(LeaveRoute)]
    public async Task GivenAnUnknownToken_WhenPosted_Then400InvalidLink(string route)
    {
        // When
        var response = await PostAsync(route, SingleUseToken.New());

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal([WaitingListMessages.InvalidLink], response.Body!.Errors);
    }

    [FunctionalTheory]
    [InlineData(ConfirmRoute, null)]
    [InlineData(ConfirmRoute, "")]
    [InlineData(LeaveRoute, null)]
    [InlineData(LeaveRoute, "   ")]
    public async Task GivenNoToken_WhenPosted_Then400InvalidLink(string route, string? token)
    {
        // When
        var response = await PostAsync(route, token);

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal([WaitingListMessages.InvalidLink], response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenAnEntry_WhenLeft_Then200AndTheEntryIsGoneAndAudited()
    {
        // Given
        var (entry, token) = await SeedAsync();

        // When
        var response = await PostAsync(LeaveRoute, token);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([WaitingListMessages.Left], response.Body!.Messages);
        Assert.Null(await StoredAsync(entry.PublicId));
        Assert.True(await AuditedAsync(nameof(LeaveWaitingListCommand), entry.PublicId));
    }

    [FunctionalFact]
    public async Task GivenAnEntryAlreadyLeft_WhenLeftAgain_Then400InvalidLink()
    {
        // Given
        var (_, token) = await SeedAsync();
        await PostAsync(LeaveRoute, token);

        // When
        var response = await PostAsync(LeaveRoute, token);

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal([WaitingListMessages.InvalidLink], response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenAConfirmedEntry_WhenLeftWithItsToken_Then200AndGone()
    {
        // Given — the token stays valid for leaving after it confirmed
        var (entry, token) = await SeedAsync(DateTime.UtcNow.AddDays(-1));

        // When
        var response = await PostAsync(LeaveRoute, token);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(await StoredAsync(entry.PublicId));
    }
}
