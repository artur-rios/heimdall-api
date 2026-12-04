using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Heimdall.WebApi.Security;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for POST /api/waiting-list (UC-70, FR-WL-01 to FR-WL-03): a new address is stored unconfirmed and
// mailed once; a repeat in another case or with spaces is the same entry; a repeat within the hour sends nothing, one
// after it sends a new link that replaces the old token; a confirmed address gets, as rarely, a link only to leave;
// and every valid join gets the same 202 body. Mail is recorded by a sender put in the logging sender's place, so the tests read what would
// have been sent rather than what was logged.
[Collection(nameof(FunctionalCollection))]
public class WaitingListControllerJoinTests(PostgresFixture db)
{
    private const string Route = "/api/waiting-list";

    private sealed class RecordingSender : IWaitingListConfirmationSender
    {
        public ConcurrentQueue<WaitingListConfirmationEmail> Sent { get; } = new();

        public Task SendAsync(WaitingListConfirmationEmail email)
        {
            Sent.Enqueue(email);
            return Task.CompletedTask;
        }

        public int To(string email) =>
            Sent.Count(sent => string.Equals(sent.To, email, StringComparison.OrdinalIgnoreCase));
    }

    private readonly RecordingSender _sender = new();

    private static string Address() => $"waiting-{Guid.NewGuid():N}@test.local";

    private WebApplicationFactory<Program> Factory() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder
            .UseEnvironment("Local")
            .ConfigureTestServices(services => services.AddSingleton<IWaitingListConfirmationSender>(_sender)));

    private static async Task<(HttpStatusCode Status, string Body)> JoinAsync(HttpClient client, string? email)
    {
        using var response = await client.PostAsJsonAsync(Route, new { email });
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task<WaitingListEntry?> StoredAsync(string email)
    {
        var address = email.Trim().ToLowerInvariant();
        await using var context = db.CreateContext();
        return await context.WaitingListEntries.AsNoTracking().SingleOrDefaultAsync(x => x.Email.ToLower() == address);
    }

    private async Task<WaitingListEntry> SeedAsync(string email, DateTime mailedAt, DateTime? confirmedAt = null)
    {
        await using var context = db.CreateContext();
        var entry = new WaitingListEntry
        {
            Email = email,
            ConfirmationTokenHash = SingleUseTokenHash.Of(SingleUseToken.New()),
            CreatedAt = mailedAt,
            LastEmailSentAt = mailedAt,
            ConfirmedAt = confirmedAt,
            PrivacyNoticeVersion = LegalBasisRecorder.CurrentPrivacyNoticeVersion
        };
        context.WaitingListEntries.Add(entry);
        await context.SaveChangesAsync();
        return entry;
    }

    private static string WithoutTimestamp(string body)
    {
        var fields = JsonNode.Parse(body)!.AsObject();
        fields.Remove("timestamp");
        return fields.ToJsonString();
    }

    // The join is processed after the response: wait until the dispatcher has drained, which a probe join to a
    // fresh address marks, since the queue is first in, first out.
    private async Task DrainAsync(HttpClient client)
    {
        var probe = Address();
        await JoinAsync(client, probe);
        await Poll.UntilAsync(() => _sender.To(probe) == 1, "The waiting-list queue did not drain");
    }

    [FunctionalFact]
    public async Task GivenANewAddress_WhenJoined_Then202AndOneUnconfirmedEntryAndOneEmail()
    {
        // Given
        await using var factory = Factory();
        using var client = factory.CreateClient();
        var email = Address();

        // When
        var (status, body) = await JoinAsync(client, email);
        await Poll.UntilAsync(() => _sender.To(email) == 1, "No confirmation email was sent");

        // Then
        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Contains(WaitingListMessages.JoinAccepted, body);
        var stored = await StoredAsync(email);
        Assert.NotNull(stored);
        Assert.Null(stored.ConfirmedAt);
        Assert.Equal(LegalBasisRecorder.CurrentPrivacyNoticeVersion, stored.PrivacyNoticeVersion);
        var sent = Assert.Single(_sender.Sent, mail => mail.To == email);
        Assert.False(sent.Confirmed);
        Assert.Equal(SingleUseTokenHash.Of(sent.Token), stored.ConfirmationTokenHash);
    }

    [FunctionalFact]
    public async Task GivenTheAddressInOtherCaseAndSpaces_WhenJoined_ThenOneEntry()
    {
        // Given
        await using var factory = Factory();
        using var client = factory.CreateClient();
        var email = Address();

        // When
        await JoinAsync(client, email);
        await JoinAsync(client, $"  {email.ToUpperInvariant()} ");
        await DrainAsync(client);

        // Then — one row, stored trimmed, and the second join came inside the hour, so one email
        await using var context = db.CreateContext();
        var rows = await context.WaitingListEntries.AsNoTracking()
            .Where(x => x.Email.ToLower() == email.ToLower()).ToListAsync();
        Assert.Equal(email, Assert.Single(rows).Email);
        Assert.Equal(1, _sender.To(email));
    }

    [FunctionalFact]
    public async Task GivenAnUnconfirmedEntryMailedNow_WhenJoinedAgain_ThenTheSame202AndNoSecondEmail()
    {
        // Given
        var email = Address();
        var entry = await SeedAsync(email, DateTime.UtcNow);
        await using var factory = Factory();
        using var client = factory.CreateClient();

        // When
        var (status, _) = await JoinAsync(client, email);
        await DrainAsync(client);

        // Then
        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Equal(0, _sender.To(email));
        Assert.Equal(entry.ConfirmationTokenHash, (await StoredAsync(email))!.ConfirmationTokenHash);
    }

    [FunctionalFact]
    public async Task GivenAnUnconfirmedEntryMailedTwoHoursAgo_WhenJoinedAgain_ThenANewLinkIsSentAndTheOldTokenNoLongerConfirms()
    {
        // Given
        var email = Address();
        var entry = await SeedAsync(email, DateTime.UtcNow.AddHours(-2));
        await using var factory = Factory();
        using var client = factory.CreateClient();

        // When
        await JoinAsync(client, email);
        await Poll.UntilAsync(() => _sender.To(email) == 1, "No new confirmation email was sent");

        // Then — the stored digest is the new token's, so the old link names no entry any more
        var stored = await StoredAsync(email);
        var sent = Assert.Single(_sender.Sent, mail => mail.To == email);
        Assert.Equal(SingleUseTokenHash.Of(sent.Token), stored!.ConfirmationTokenHash);
        Assert.NotEqual(entry.ConfirmationTokenHash, stored.ConfirmationTokenHash);
    }

    [FunctionalFact]
    public async Task GivenAConfirmedEntryMailedTwoHoursAgo_WhenJoinedAgain_ThenALeaveLinkIsSentThatReplacesTheOldToken()
    {
        // Given — a member who lost their email has no other way to leave the list
        var email = Address();
        var entry = await SeedAsync(email, DateTime.UtcNow.AddHours(-2), confirmedAt: DateTime.UtcNow.AddHours(-2));
        await using var factory = Factory();
        using var client = factory.CreateClient();

        // When
        await JoinAsync(client, email);
        await Poll.UntilAsync(() => _sender.To(email) == 1, "No leave link was sent");

        // Then — the email offers only leaving, and its token is the entry's now
        var sent = Assert.Single(_sender.Sent, mail => mail.To == email);
        Assert.True(sent.Confirmed);
        var stored = await StoredAsync(email);
        Assert.Equal(SingleUseTokenHash.Of(sent.Token), stored!.ConfirmationTokenHash);
        Assert.NotEqual(entry.ConfirmationTokenHash, stored.ConfirmationTokenHash);
        Assert.Equal(entry.ConfirmedAt!.Value, stored.ConfirmedAt!.Value, TimeSpan.FromMilliseconds(1));
    }

    [FunctionalFact]
    public async Task GivenAConfirmedEntryMailedNow_WhenJoinedAgain_ThenTheSame202AndNoEmail()
    {
        // Given
        var email = Address();
        await SeedAsync(email, DateTime.UtcNow, confirmedAt: DateTime.UtcNow);
        await using var factory = Factory();
        using var client = factory.CreateClient();

        // When
        var (status, _) = await JoinAsync(client, email);
        await DrainAsync(client);

        // Then
        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Equal(0, _sender.To(email));
    }

    [FunctionalFact]
    public async Task GivenEachCase_WhenJoined_ThenTheResponseBodiesAreIdentical()
    {
        // Given a new, an unconfirmed and a confirmed address
        var unconfirmed = Address();
        var confirmed = Address();
        await SeedAsync(unconfirmed, DateTime.UtcNow);
        await SeedAsync(confirmed, DateTime.UtcNow.AddDays(-2), confirmedAt: DateTime.UtcNow.AddDays(-1));
        await using var factory = Factory();
        using var client = factory.CreateClient();

        // When
        var answers = new[]
        {
            await JoinAsync(client, Address()), await JoinAsync(client, unconfirmed), await JoinAsync(client, confirmed)
        };

        // Then — every field but the per-response timestamp is the same, as AF-12a's comparison does it
        Assert.All(answers, answer => Assert.Equal(HttpStatusCode.Accepted, answer.Status));
        Assert.Single(answers.Select(answer => WithoutTimestamp(answer.Body)).Distinct());
    }

    [FunctionalFact]
    public async Task GivenAnInvalidEmail_WhenJoined_Then400EmailInvalidAndNothingStored()
    {
        // Given
        await using var factory = Factory();
        using var client = factory.CreateClient();

        // When
        var (status, body) = await JoinAsync(client, "not-an-address");

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains(WaitingListMessages.EmailInvalid, body);
        Assert.Null(await StoredAsync("not-an-address"));
    }

    [FunctionalFact]
    public async Task GivenNoWaitingListLink_WhenJoined_Then503AndNothingStored()
    {
        // Given — the link is read once, while the host starts
        var saved = Environment.GetEnvironmentVariable(PublicHostSettings.WaitingListUrlVariable);
        var email = Address();
        (HttpStatusCode Status, string Body) answer;

        try
        {
            Environment.SetEnvironmentVariable(PublicHostSettings.WaitingListUrlVariable, null);
            await using var factory = Factory();
            using var client = factory.CreateClient();

            // When
            answer = await JoinAsync(client, email);
        }
        finally
        {
            Environment.SetEnvironmentVariable(PublicHostSettings.WaitingListUrlVariable, saved);
        }

        // Then
        Assert.Equal(HttpStatusCode.ServiceUnavailable, answer.Status);
        Assert.Contains(WaitingListMessages.WaitingListClosed, answer.Body);
        Assert.Null(await StoredAsync(email));
    }
}
