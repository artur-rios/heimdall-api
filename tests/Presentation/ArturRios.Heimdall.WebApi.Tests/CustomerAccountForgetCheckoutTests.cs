using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using ArturRios.Billing;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for DELETE /api/customer-accounts/{accountId}/pending-checkout (UC-84, FR-BI-25): a System Admin
// forgets a pending checkout whose subscription never reached the account, so its holder can check out again. The
// provider is asked first, and only a checkout nothing more can be paid through is forgotten. The listing (UC-81)
// and the holder's own account (UC-75) show whether one is pending, and since when. No test reaches a provider.
[Collection(nameof(FunctionalCollection))]
public class CustomerAccountForgetCheckoutTests(PostgresFixture db)
{
    private const string CheckoutId = "chk_stranded";

    private static readonly DateTime s_startedAt = new(2026, 12, 17, 9, 30, 0, DateTimeKind.Utc);

    private static WebApiHost<Program> StartHost(FakeBillingProvider fake, bool billingOn = true)
    {
        var options = new WebApiHostOptions
        {
            EnvironmentName = "local",
            ConfigureServices = services => services.AddSingleton<IBillingProvider>(fake)
        };

        return WebApiHost<Program>.Start(billingOn ? options.Enable() : options);
    }

    private static string Route(Guid accountId) => $"/api/customer-accounts/{accountId}/pending-checkout";

    private static string SystemAdmin => TestTokens.ForRole((int)Roles.SystemAdmin);

    private static async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(
        WebApiHost<Program> host, HttpMethod method, string route, string? token)
    {
        using var request = new HttpRequestMessage(method, route);

        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        var response = await host.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(string.IsNullOrEmpty(text) ? "{}" : text);

        return (response.StatusCode, document.RootElement.Clone());
    }

    private static Task<(HttpStatusCode Status, JsonElement Body)> ForgetAsync(
        WebApiHost<Program> host, Guid accountId, string? token = null) =>
        SendAsync(host, HttpMethod.Delete, Route(accountId), token ?? SystemAdmin);

    private static string[] Errors(JsonElement body) =>
        [.. body.GetProperty("errors").EnumerateArray().Select(x => x.GetString()!)];

    /// <summary>A customer's account whose checkout <c>fake</c> gave is pending since <see cref="s_startedAt" />.</summary>
    private async Task<(CustomerAccount Account, Person Holder)> PendingAsync(
        FakeBillingProvider fake, Action<CustomerAccount>? change = null)
    {
        var account = await CustomerSeeds.AccountAsync(db, null, CustomerAccountStatuses.NoPlan);
        var holder = await CustomerSeeds.HolderAsync(db, account);

        await using var context = db.CreateContext();
        context.Attach(account);
        account.RecordCheckout(fake.Name, CheckoutId, s_startedAt);
        change?.Invoke(account);
        await context.SaveChangesAsync();

        return (account, holder);
    }

    private async Task<CustomerAccount> ReloadAsync(CustomerAccount account)
    {
        await using var context = db.CreateContext();
        return await context.CustomerAccounts.AsNoTracking().SingleAsync(x => x.Id == account.Id);
    }

    private async Task<List<string>> AuditActionsAsync(Guid target)
    {
        await using var context = db.CreateContext();
        return await context.AuditLogs.AsNoTracking()
            .Where(x => x.TargetId == target).OrderBy(x => x.Id).Select(x => x.Action).ToListAsync();
    }

    private async Task<AuditLog?> AuditAsync(string action, Guid target)
    {
        await using var context = db.CreateContext();
        return await context.AuditLogs.AsNoTracking().SingleOrDefaultAsync(x => x.Action == action && x.TargetId == target);
    }

    /// <summary>The account as <c>GET /api/customer-accounts</c> lists it, found page by page.</summary>
    private static async Task<JsonElement> ListedAsync(WebApiHost<Program> host, Guid accountId)
    {
        for (var page = 1; ; page++)
        {
            var (status, body) = await SendAsync(
                host, HttpMethod.Get, $"/api/customer-accounts?pageNumber={page}&pageSize=100", SystemAdmin);
            Assert.Equal(HttpStatusCode.OK, status);
            var items = body.GetProperty("data").EnumerateArray().ToList();

            foreach (var item in items.Where(item => item.GetProperty("id").GetGuid() == accountId))
            {
                return item;
            }

            Assert.True(items.Count == 100, $"Account {accountId} is not listed.");
        }
    }

    [FunctionalFact]
    public async Task GivenAPaidCheckoutWhoseSubscriptionNeverArrived_WhenASystemAdminForgetsIt_ThenTheAccountForgetsIt()
    {
        // Given — the AF-79j case: paid at the provider, its event recorded without an account
        var fake = new FakeBillingProvider { CheckoutStateResult = FakeBillingProvider.CheckoutState(CheckoutStates.Paid) };
        using var host = StartHost(fake);
        var (account, _) = await PendingAsync(fake);

        // When
        var (status, body) = await ForgetAsync(host, account.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(CustomerAccountMessages.PendingCheckoutForgotten, body.GetProperty("messages")[0].GetString());
        Assert.Equal(account.PublicId, body.GetProperty("data").GetProperty("id").GetGuid());
        Assert.Equal([CheckoutId], fake.CheckoutStateReads);
        Assert.Empty(fake.CanceledCheckouts);
        var stored = await ReloadAsync(account);
        Assert.Null(stored.PendingCheckoutId);
        Assert.Null(stored.PendingCheckoutProvider);
        Assert.Null(stored.PendingCheckoutAt);
        Assert.Equal(CustomerAccountStatuses.NoPlan, stored.Status);
    }

    [FunctionalFact]
    public async Task GivenAForgottenCheckout_WhenTheHolderChecksOutAgain_ThenANewCheckoutStarts()
    {
        // Given
        var fake = new FakeBillingProvider { CheckoutStateResult = FakeBillingProvider.CheckoutState(CheckoutStates.Paid) };
        using var host = StartHost(fake);
        var (account, holder) = await PendingAsync(fake);

        // Before — UC-76 refuses while the paid checkout is remembered (AF-76j)
        var refused = await CheckoutAsync(host, holder);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Equal([CustomerAccountMessages.PaymentBeingConfirmed], Errors(refused.Body));

        // When
        Assert.Equal(HttpStatusCode.OK, (await ForgetAsync(host, account.PublicId)).Status);

        // Then — no earlier checkout is asked about
        fake.CheckoutStateReads.Clear();
        var (status, _) = await CheckoutAsync(host, holder);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Empty(fake.CheckoutStateReads);
        Assert.Single(fake.Checkouts);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> CheckoutAsync(
        WebApiHost<Program> host, Person holder)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/customer-account/checkout")
        {
            Content = new StringContent("""{"plan":"starter","cycle":"monthly"}""", System.Text.Encoding.UTF8,
                "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer", TestTokens.For(holder.PublicId, (int)Roles.ScopeAdmin));
        var response = await host.Client.SendAsync(request);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        return (response.StatusCode, document.RootElement.Clone());
    }

    [FunctionalFact]
    public async Task GivenAForgottenCheckout_WhenAudited_ThenTheCommandAndTheCheckoutItForgotAreRecorded()
    {
        // Given
        var fake = new FakeBillingProvider { CheckoutStateResult = FakeBillingProvider.CheckoutState(CheckoutStates.Paid) };
        using var host = StartHost(fake);
        var (account, _) = await PendingAsync(fake);

        // When
        await ForgetAsync(host, account.PublicId);

        // Then — the System Admin's entry, then the checkout's
        Assert.Equal(
            ["ForgetPendingCheckoutCommand", $"PendingCheckoutForgotten:{CheckoutId}"],
            await AuditActionsAsync(account.PublicId));
        var entry = await AuditAsync("ForgetPendingCheckoutCommand", account.PublicId);
        Assert.True(entry!.Succeeded);
        Assert.Equal((int)Roles.SystemAdmin, entry.ActorRole);
    }

    [FunctionalTheory]
    [InlineData(CheckoutStates.Open, CustomerAccountMessages.CheckoutStillOpen)]
    [InlineData(CheckoutStates.Processing, CustomerAccountMessages.CheckoutPaymentProcessing)]
    public async Task GivenACheckoutThatCanStillBePaid_WhenForgettingIt_Then409AndKeptAndTheRefusalAudited(
        CheckoutStates state, string refusal)
    {
        // Given
        var fake = new FakeBillingProvider { CheckoutStateResult = FakeBillingProvider.CheckoutState(state) };
        using var host = StartHost(fake);
        var (account, _) = await PendingAsync(fake);
        var since = DateTime.UtcNow.AddSeconds(-1);

        // When
        var (status, body) = await ForgetAsync(host, account.PublicId);

        // Then — a refusal is audited as every refusal is, with its reason and no target
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal([refusal], Errors(body));
        Assert.Equal(CheckoutId, (await ReloadAsync(account)).PendingCheckoutId);
        Assert.Empty(fake.CanceledCheckouts);
        await using var context = db.CreateContext();
        Assert.True(await context.AuditLogs.AsNoTracking().AnyAsync(x =>
            x.Action == "ForgetPendingCheckoutCommand" && !x.Succeeded && x.FailureReason == refusal &&
            x.CreatedAt >= since));
        Assert.Empty(await AuditActionsAsync(account.PublicId));
    }

    [FunctionalFact]
    public async Task GivenTheProviderUnreachable_WhenForgettingACheckout_Then503AndKept()
    {
        // Given
        var fake = new FakeBillingProvider { CheckoutStateResult = BillingResult<CheckoutStatus>.Unavailable() };
        using var host = StartHost(fake);
        var (account, _) = await PendingAsync(fake);

        // When
        var (status, body) = await ForgetAsync(host, account.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal([CustomerAccountMessages.BillingUnavailable], Errors(body));
        Assert.Equal(CheckoutId, (await ReloadAsync(account)).PendingCheckoutId);
    }

    [FunctionalFact]
    public async Task GivenBillingOff_WhenForgettingACheckout_Then503AndTheProviderIsNotAsked()
    {
        // Given
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake, billingOn: false);
        var (account, _) = await PendingAsync(fake);

        // When
        var (status, body) = await ForgetAsync(host, account.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal([CustomerAccountMessages.BillingUnavailable], Errors(body));
        Assert.Empty(fake.CheckoutStateReads);
        Assert.Equal(CheckoutId, (await ReloadAsync(account)).PendingCheckoutId);
    }

    [FunctionalFact]
    public async Task GivenAnUnknownAccount_WhenForgettingItsCheckout_Then404()
    {
        // Given
        using var host = StartHost(new FakeBillingProvider());

        // When
        var (status, body) = await ForgetAsync(host, Guid.NewGuid());

        // Then
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal([CustomerAccountMessages.AccountNotFound], Errors(body));
    }

    [FunctionalFact]
    public async Task GivenNoPendingCheckout_WhenForgettingOne_Then409()
    {
        // Given
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (account, _) = await PendingAsync(fake, a => a.ForgetCheckout());

        // When
        var (status, body) = await ForgetAsync(host, account.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal([CustomerAccountMessages.NoPendingCheckout], Errors(body));
        Assert.Empty(fake.CheckoutStateReads);
    }

    [FunctionalFact]
    public async Task GivenASubscription_WhenForgettingTheCheckout_Then409AndNothingChanges()
    {
        // Given
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (account, _) = await PendingAsync(fake, a =>
        {
            a.BillingSubscriptionId = $"sub_live_{Guid.NewGuid():N}";
            a.BillingProvider = fake.Name;
        });

        // When
        var (status, body) = await ForgetAsync(host, account.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal([CustomerAccountMessages.SubscribedNoPendingCheckout], Errors(body));
        Assert.Equal(CheckoutId, (await ReloadAsync(account)).PendingCheckoutId);
    }

    [FunctionalFact]
    public async Task GivenTheSubscriptionAppliedWhileTheProviderWasAsked_WhenForgetting_Then409AndTheEventStands()
    {
        // Given — the checkout's event is applied, forgetting it and attaching its subscription, mid-request
        var fake = new FakeBillingProvider { CheckoutStateResult = FakeBillingProvider.CheckoutState(CheckoutStates.Paid) };
        using var host = StartHost(fake);
        var (account, _) = await PendingAsync(fake);
        var subscription = $"sub_arrived_{Guid.NewGuid():N}";
        fake.WhileReadingCheckoutState = async () =>
        {
            await using var context = db.CreateContext();
            await context.CustomerAccounts.Where(x => x.Id == account.Id).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.PendingCheckoutId, (string?)null)
                .SetProperty(x => x.PendingCheckoutProvider, (string?)null)
                .SetProperty(x => x.PendingCheckoutAt, (DateTime?)null)
                .SetProperty(x => x.BillingSubscriptionId, subscription)
                .SetProperty(x => x.BillingProvider, fake.Name)
                .SetProperty(x => x.Status, CustomerAccountStatuses.Active));
        };

        // When
        var (status, body) = await ForgetAsync(host, account.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal([CustomerAccountMessages.AccountChangedMeanwhile], Errors(body));
        var stored = await ReloadAsync(account);
        Assert.Equal(subscription, stored.BillingSubscriptionId);
        Assert.Equal(CustomerAccountStatuses.Active, stored.Status);
    }

    [FunctionalFact]
    public async Task GivenANewCheckoutRecordedWhileTheProviderWasAsked_WhenForgetting_Then409AndTheNewOneIsKept()
    {
        // Given — the old checkout expired, and the customer opened another meanwhile
        var fake = new FakeBillingProvider { CheckoutStateResult = FakeBillingProvider.CheckoutState(CheckoutStates.Expired) };
        using var host = StartHost(fake);
        var (account, _) = await PendingAsync(fake);
        fake.WhileReadingCheckoutState = async () =>
        {
            await using var context = db.CreateContext();
            await context.CustomerAccounts.Where(x => x.Id == account.Id).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.PendingCheckoutId, "chk_new"));
        };

        // When
        var (status, body) = await ForgetAsync(host, account.PublicId);

        // Then — the provider was never asked about the new one
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal([CustomerAccountMessages.AccountChangedMeanwhile], Errors(body));
        Assert.Equal("chk_new", (await ReloadAsync(account)).PendingCheckoutId);
    }

    [FunctionalTheory]
    [InlineData(Roles.ScopeAdmin)]
    [InlineData(Roles.User)]
    public async Task GivenACallerWhoIsNotASystemAdmin_WhenForgettingACheckout_Then403AndKept(Roles role)
    {
        // Given — the holder themselves included: a Scope Admin
        var fake = new FakeBillingProvider { CheckoutStateResult = FakeBillingProvider.CheckoutState(CheckoutStates.Paid) };
        using var host = StartHost(fake);
        var (account, holder) = await PendingAsync(fake);
        var token = role == Roles.ScopeAdmin
            ? TestTokens.For(holder.PublicId, (int)role)
            : TestTokens.ForRole((int)role);

        // When
        var (status, _) = await ForgetAsync(host, account.PublicId, token);

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Empty(fake.CheckoutStateReads);
        Assert.Equal(CheckoutId, (await ReloadAsync(account)).PendingCheckoutId);
    }

    [FunctionalFact]
    public async Task GivenNoToken_WhenForgettingACheckout_Then401()
    {
        // Given
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (account, _) = await PendingAsync(fake);

        // When
        using var response = await host.Client.DeleteAsync(Route(account.PublicId));

        // Then
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(fake.CheckoutStateReads);
    }

    [FunctionalFact]
    public async Task GivenAPendingCheckout_WhenListed_ThenItIsShownWithWhenItStartedAndGoneOnceForgotten()
    {
        // Given
        var fake = new FakeBillingProvider { CheckoutStateResult = FakeBillingProvider.CheckoutState(CheckoutStates.Paid) };
        using var host = StartHost(fake);
        var (account, _) = await PendingAsync(fake);

        // When
        var before = await ListedAsync(host, account.PublicId);
        await ForgetAsync(host, account.PublicId);
        var after = await ListedAsync(host, account.PublicId);

        // Then
        Assert.True(before.GetProperty("pendingCheckout").GetBoolean());
        Assert.Equal(s_startedAt, before.GetProperty("pendingCheckoutAt").GetDateTime().ToUniversalTime());
        Assert.False(after.GetProperty("pendingCheckout").GetBoolean());
        Assert.Equal(JsonValueKind.Null, after.GetProperty("pendingCheckoutAt").ValueKind);
    }

    [FunctionalFact]
    public async Task GivenAPendingCheckout_WhenTheHolderReadsTheirAccount_ThenTheyReadItToo()
    {
        // Given
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (_, holder) = await PendingAsync(fake);

        // When
        var (status, body) = await SendAsync(
            host, HttpMethod.Get, "/api/customer-account", TestTokens.For(holder.PublicId, (int)Roles.ScopeAdmin));

        // Then
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("data").GetProperty("pendingCheckout").GetBoolean());
    }
}
