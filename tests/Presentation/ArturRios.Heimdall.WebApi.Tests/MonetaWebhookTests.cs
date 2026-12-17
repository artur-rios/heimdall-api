using System.Net;
using System.Text;
using System.Text.Json;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Heimdall.WebApi.Tests.Support.Moneta;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for POST /api/billing/moneta/webhook (UC-79, FR-BI-17), end to end: the host runs with Moneta's
// package registered from HEIMDALL_MONETA_* settings, and each request is a subscription event signed the way Moneta
// signs it, its reference proved with the webhook secret. They pin how Moneta's lifecycle moves an account: PastDue
// while it retries, Suspended (unpaid) when it gives up or a dispute is lost, Canceled when the subscription ends. No
// test reaches Moneta: reading a webhook calls nothing.
[Collection(nameof(FunctionalCollection))]
public class MonetaWebhookTests(PostgresFixture db)
{
    private const string Route = "/api/billing/moneta/webhook";

    private static WebApiHost<Program> StartHost(RecordingLogger<ReceiveBillingEventCommandHandler>? logs = null)
    {
        var options = new WebApiHostOptions
        {
            EnvironmentName = "local",
            ConfigureServices = services =>
            {
                if (logs is not null)
                {
                    services.AddSingleton<ILogger<ReceiveBillingEventCommandHandler>>(logs);
                }
            }
        };

        options.Configuration[BillingOptions.ProviderVariable] = "moneta";
        options.Configuration["HEIMDALL_MONETA_BASE_URL"] = "https://moneta-api-hml.techcraftsmen.net";
        options.Configuration["HEIMDALL_MONETA_API_KEY"] = "mk_test";
        options.Configuration["HEIMDALL_MONETA_WEBHOOK_SECRET"] = MonetaPayloads.Secret;
        options.Configuration["HEIMDALL_MONETA_PRICE_IDS"] = MonetaPayloads.PriceIds;
        options.Configuration["HEIMDALL_MONETA_SUCCESS_URL"] = "https://heimdall-hml.techcraftsmen.net/billing?checkout=completed";
        options.Configuration["HEIMDALL_MONETA_CANCEL_URL"] = "https://heimdall-hml.techcraftsmen.net/billing";

        return WebApiHost<Program>.Start(options);
    }

    private static string NewId(string prefix) => $"{prefix}_{Guid.NewGuid():N}";

    /// <summary>Posts <paramref name="body" />, signed with the test secret unless other headers are given.</summary>
    private static async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(
        WebApiHost<Program> host, string body, string eventId, IReadOnlyDictionary<string, string>? headers = null,
        string route = Route)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, route)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

        foreach (var (name, value) in headers ?? MonetaSigner.Sign(body, MonetaPayloads.Secret, DateTimeOffset.UtcNow, eventId))
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        var response = await host.Client.SendAsync(request);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        return (response.StatusCode, document.RootElement.Clone());
    }

    /// <summary>Sends a subscription event for <paramref name="account" />, Moneta-signed; answers the event's id.</summary>
    private static async Task<(HttpStatusCode Status, string EventId)> SendAsync(
        WebApiHost<Program> host, string type, string state, string subscriptionId, Guid? account,
        string priceId = "price_growth_m", string? proofSecret = null, bool cancelAtPeriodEnd = false)
    {
        var eventId = NewId("evt");
        var body = MonetaPayloads.Subscription(type, state, subscriptionId, priceId, account?.ToString(),
            DateTimeOffset.UtcNow, eventId, proofSecret: proofSecret, cancelAtPeriodEnd: cancelAtPeriodEnd);
        var (status, _) = await PostAsync(host, body, eventId);

        return (status, eventId);
    }

    /// <summary>An account on growth, holding <paramref name="subscriptionId" /> at Moneta, in <paramref name="status" />.</summary>
    private async Task<CustomerAccount> SubscriberAsync(
        string subscriptionId, CustomerAccountStatuses status = CustomerAccountStatuses.Active, bool withScope = true,
        Action<CustomerAccount>? change = null)
    {
        var account = await CustomerSeeds.AccountAsync(db, Plan.GrowthId, status);

        if (withScope)
        {
            await CustomerSeeds.BilledScopeAsync(db, account);
        }

        await using var context = db.CreateContext();
        context.Attach(account);
        account.BillingProvider = "moneta";
        account.BillingCustomerId = "cus_heimdall";
        account.BillingSubscriptionId = subscriptionId;
        account.BillingCycle = BillingCycles.Monthly;
        change?.Invoke(account);
        await context.SaveChangesAsync();

        return account;
    }

    private async Task<CustomerAccount> ReloadAsync(CustomerAccount account)
    {
        await using var context = db.CreateContext();

        return await context.CustomerAccounts.AsNoTracking().SingleAsync(x => x.Id == account.Id);
    }

    private async Task<BillingEvent> RecordedAsync(string eventId)
    {
        await using var context = db.CreateContext();

        return await context.BillingEvents.AsNoTracking().SingleAsync(x => x.ProviderEventId == eventId);
    }

    [FunctionalFact]
    public async Task GivenActiveAccount_WhenMonetaSendsPastDue_ThenPastDueWithoutGrace()
    {
        using var host = StartHost();
        var subscription = NewId("sub");
        var account = await SubscriberAsync(subscription);

        var (status, eventId) = await SendAsync(host, "subscription.updated", "PastDue", subscription, account.PublicId);

        Assert.Equal(HttpStatusCode.OK, status);
        var after = await ReloadAsync(account);
        Assert.Equal(CustomerAccountStatuses.PastDue, after.Status);
        Assert.Equal(LapseCauses.PaymentFailed, after.LapseCause);
        Assert.Null(after.GraceEndsAt);
        Assert.True((await RecordedAsync(eventId)).Applied);
    }

    [FunctionalFact]
    public async Task GivenPastDueAccount_WhenMonetaSendsSuspended_ThenSuspendedAndScopesRefuse402()
    {
        using var host = StartHost();
        var subscription = NewId("sub");
        var account = await CustomerSeeds.AccountAsync(db, Plan.GrowthId, CustomerAccountStatuses.PastDue);
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        await using (var context = db.CreateContext())
        {
            context.Attach(account);
            account.BillingProvider = "moneta";
            account.BillingSubscriptionId = subscription;
            account.LapseCause = LapseCauses.PaymentFailed;
            await context.SaveChangesAsync();
        }

        var email = $"user-{Guid.NewGuid():N}@test.local";
        await Seeds.PersonAsync(db, Roles.User, new PersonOptions { Email = email, MemberOf = scope });

        var (status, _) = await SendAsync(host, "subscription.suspended", "Suspended", subscription, account.PublicId);

        Assert.Equal(HttpStatusCode.OK, status);
        var after = await ReloadAsync(account);
        Assert.Equal(CustomerAccountStatuses.Suspended, after.Status);
        Assert.NotNull(after.SuspendedAt);
        Assert.Null(after.DeletionDueAt);
        Assert.Equal(subscription, after.BillingSubscriptionId);

        var login = await host.Client.PostAsync("/api/auth/login", new StringContent(
            JsonSerializer.Serialize(new { email, password = Seeds.Password, scopeId = scope.PublicId }),
            Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.PaymentRequired, login.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenActiveAccount_WhenMonetaSendsSuspended_ThenSuspended()
    {
        // A lost dispute: Moneta suspends at once.
        using var host = StartHost();
        var subscription = NewId("sub");
        var account = await SubscriberAsync(subscription);

        var (status, _) = await SendAsync(host, "subscription.suspended", "Suspended", subscription, account.PublicId);

        Assert.Equal(HttpStatusCode.OK, status);
        var after = await ReloadAsync(account);
        Assert.Equal(CustomerAccountStatuses.Suspended, after.Status);
        Assert.Null(after.DeletionDueAt);
    }

    [FunctionalFact]
    public async Task GivenSuspendedAccount_WhenMonetaSendsReactivated_ThenActive()
    {
        using var host = StartHost();
        var subscription = NewId("sub");
        var account = await SubscriberAsync(subscription, CustomerAccountStatuses.Suspended,
            change: a =>
            {
                a.SuspendedAt = DateTime.UtcNow.AddDays(-3);
                a.LapseCause = LapseCauses.PaymentFailed;
            });

        var (status, _) = await SendAsync(host, "subscription.reactivated", "Active", subscription, account.PublicId);

        Assert.Equal(HttpStatusCode.OK, status);
        var after = await ReloadAsync(account);
        Assert.Equal(CustomerAccountStatuses.Active, after.Status);
        Assert.Null(after.SuspendedAt);
        Assert.Null(after.LapseCause);
    }

    [FunctionalFact]
    public async Task GivenSuspendedAccount_WhenMonetaSendsCanceled_ThenDeletionDueInNinetyDays()
    {
        using var host = StartHost();
        var subscription = NewId("sub");
        var suspendedAt = DateTime.UtcNow.AddDays(-3);
        var account = await SubscriberAsync(subscription, CustomerAccountStatuses.Suspended,
            change: a =>
            {
                a.SuspendedAt = suspendedAt;
                a.LapseCause = LapseCauses.PaymentFailed;
            });
        var before = DateTime.UtcNow;

        var (status, _) = await SendAsync(host, "subscription.canceled", "Canceled", subscription, account.PublicId);

        Assert.Equal(HttpStatusCode.OK, status);
        var after = await ReloadAsync(account);
        Assert.Equal(CustomerAccountStatuses.Suspended, after.Status);
        Assert.InRange(after.DeletionDueAt!.Value, before.AddDays(90).AddMinutes(-1), DateTime.UtcNow.AddDays(90));
        Assert.Equal(suspendedAt, after.SuspendedAt!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Null(after.BillingSubscriptionId);
    }

    [FunctionalFact]
    public async Task GivenActiveAccount_WhenMonetaSendsCanceled_ThenGraceStarts()
    {
        using var host = StartHost();
        var subscription = NewId("sub");
        var account = await SubscriberAsync(subscription);

        var (status, _) = await SendAsync(host, "subscription.canceled", "Canceled", subscription, account.PublicId);

        Assert.Equal(HttpStatusCode.OK, status);
        var after = await ReloadAsync(account);
        Assert.Equal(CustomerAccountStatuses.PastDue, after.Status);
        Assert.Equal(LapseCauses.SubscriptionEnded, after.LapseCause);
        Assert.NotNull(after.GraceEndsAt);
        Assert.Null(after.BillingSubscriptionId);
    }

    [FunctionalFact]
    public async Task GivenActiveAccount_WhenTheCustomerCancelsAtPeriodEnd_ThenTheAccountSaysItEnds()
    {
        // Canceling in Moneta's customer area ends the subscription when its period ends: until then it is active,
        // and Billing must not say it renews.
        using var host = StartHost();
        var subscription = NewId("sub");
        var account = await SubscriberAsync(subscription);

        var (status, _) = await SendAsync(host, "subscription.updated", "Active", subscription, account.PublicId,
            cancelAtPeriodEnd: true);

        Assert.Equal(HttpStatusCode.OK, status);
        var after = await ReloadAsync(account);
        Assert.Equal(CustomerAccountStatuses.Active, after.Status);
        Assert.True(after.CancelsAtPeriodEnd);
    }

    [FunctionalFact]
    public async Task GivenACancelAtPeriodEnd_WhenTheCustomerUndoesIt_ThenTheAccountRenewsAgain()
    {
        using var host = StartHost();
        var subscription = NewId("sub");
        var account = await SubscriberAsync(subscription, change: a => a.CancelsAtPeriodEnd = true);

        var (status, _) = await SendAsync(host, "subscription.updated", "Active", subscription, account.PublicId);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False((await ReloadAsync(account)).CancelsAtPeriodEnd);
    }

    [FunctionalFact]
    public async Task GivenACancelAtPeriodEnd_WhenThePeriodEnds_ThenGraceStartsAndTheFlagIsCleared()
    {
        using var host = StartHost();
        var subscription = NewId("sub");
        var account = await SubscriberAsync(subscription, change: a => a.CancelsAtPeriodEnd = true);

        var (status, _) = await SendAsync(host, "subscription.canceled", "Canceled", subscription, account.PublicId);

        Assert.Equal(HttpStatusCode.OK, status);
        var after = await ReloadAsync(account);
        Assert.Equal(CustomerAccountStatuses.PastDue, after.Status);
        Assert.False(after.CancelsAtPeriodEnd);
    }

    [FunctionalFact]
    public async Task GivenSuspendedEventForAccountBillingNoScope_WhenReceived_ThenSuspendedHoldingTheSubscription()
    {
        // Moneta still holds the subscription and its open bill: forgetting it would let the customer check out a
        // second one and be charged twice. Kept, it refuses a new checkout, and paying the bill restores the account.
        using var host = StartHost();
        var subscription = NewId("sub");
        var account = await SubscriberAsync(subscription, withScope: false);

        var (status, _) = await SendAsync(host, "subscription.suspended", "Suspended", subscription, account.PublicId);

        Assert.Equal(HttpStatusCode.OK, status);
        var after = await ReloadAsync(account);
        Assert.Equal(CustomerAccountStatuses.Suspended, after.Status);
        Assert.Equal(subscription, after.BillingSubscriptionId);
        Assert.Equal("moneta", after.BillingProvider);
        Assert.NotNull(after.SuspendedAt);
        Assert.Null(after.DeletionDueAt);
    }

    [FunctionalFact]
    public async Task GivenSuspendedAccountBillingNoScope_WhenMonetaSendsCanceled_ThenNoPlanWithNoDeletionCountdown()
    {
        // No scope to delete, so no countdown and no "will be deleted" notice: the account simply leaves its plan,
        // free to check out again.
        using var host = StartHost();
        var subscription = NewId("sub");
        var account = await SubscriberAsync(subscription, CustomerAccountStatuses.Suspended, withScope: false,
            change: a =>
            {
                a.SuspendedAt = DateTime.UtcNow.AddDays(-30);
                a.LapseCause = LapseCauses.PaymentFailed;
            });

        var (status, eventId) = await SendAsync(host, "subscription.canceled", "Canceled", subscription,
            account.PublicId);

        Assert.Equal(HttpStatusCode.OK, status);
        var after = await ReloadAsync(account);
        Assert.Equal(CustomerAccountStatuses.NoPlan, after.Status);
        Assert.Null(after.PlanId);
        Assert.Null(after.BillingSubscriptionId);
        Assert.Null(after.SuspendedAt);
        Assert.Null(after.DeletionDueAt);
        Assert.True((await RecordedAsync(eventId)).Applied);
    }

    [FunctionalFact]
    public async Task GivenSuspendedAccountBillingNoScope_WhenTheBillIsPaid_ThenActiveOnItsPlan()
    {
        using var host = StartHost();
        var subscription = NewId("sub");
        var account = await SubscriberAsync(subscription, CustomerAccountStatuses.Suspended, withScope: false,
            change: a =>
            {
                a.SuspendedAt = DateTime.UtcNow.AddDays(-3);
                a.LapseCause = LapseCauses.PaymentFailed;
            });

        var (status, _) = await SendAsync(host, "subscription.reactivated", "Active", subscription, account.PublicId);

        Assert.Equal(HttpStatusCode.OK, status);
        var after = await ReloadAsync(account);
        Assert.Equal(CustomerAccountStatuses.Active, after.Status);
        Assert.Equal(Plan.GrowthId, after.PlanId);
        Assert.Equal(subscription, after.BillingSubscriptionId);
        Assert.Null(after.SuspendedAt);
    }

    [FunctionalFact]
    public async Task GivenNewSubscription_WhenLateCanceledEventForOldSubscriptionArrives_ThenNewSubscriptionKept()
    {
        // Review focus 1.
        using var host = StartHost();
        var current = NewId("sub");
        var account = await SubscriberAsync(current);

        var (status, eventId) = await SendAsync(host, "subscription.canceled", "Canceled", NewId("sub_old"),
            account.PublicId);

        Assert.Equal(HttpStatusCode.OK, status);
        var after = await ReloadAsync(account);
        Assert.Equal(CustomerAccountStatuses.Active, after.Status);
        Assert.Equal(current, after.BillingSubscriptionId);
        Assert.False((await RecordedAsync(eventId)).Applied);
    }

    [FunctionalFact]
    public async Task GivenReferenceSignedWithAnotherSecret_WhenReceived_ThenRecordedWithoutAccount()
    {
        // Review focus 3: a reference only counts with its proof, so a forged or another app's names no account.
        using var host = StartHost();
        var account = await CustomerSeeds.AccountAsync(db, null, CustomerAccountStatuses.NoPlan);

        var (status, eventId) = await SendAsync(host, "subscription.created", "Active", NewId("sub"), account.PublicId,
            proofSecret: "whsec_b3RoZXItYXBwLXNlY3JldA==");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(CustomerAccountStatuses.NoPlan, (await ReloadAsync(account)).Status);
        var recorded = await RecordedAsync(eventId);
        Assert.Null(recorded.CustomerAccountId);
        Assert.False(recorded.Applied);
    }

    [FunctionalFact]
    public async Task GivenOtherAppsPrice_WhenReceived_ThenRecordedWithoutAccountAndNoWarning()
    {
        // The customer area is shared across apps, so Moneta sends Heimdall every app's events.
        var logs = new RecordingLogger<ReceiveBillingEventCommandHandler>();
        using var host = StartHost(logs);

        var (status, eventId) = await SendAsync(host, "subscription.created", "Active", NewId("sub"), Guid.NewGuid(),
            "price_of_another_app", "whsec_b3RoZXItYXBwLXNlY3JldA==");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Null((await RecordedAsync(eventId)).CustomerAccountId);
        Assert.DoesNotContain(logs.Entries, entry => entry.Level >= LogLevel.Warning);
        Assert.Contains(logs.Entries, entry => entry.Level == LogLevel.Debug);
    }

    [FunctionalFact]
    public async Task GivenAnUnknownMonetaState_WhenReceived_ThenRecordedNotAppliedWithAWarning()
    {
        var logs = new RecordingLogger<ReceiveBillingEventCommandHandler>();
        using var host = StartHost(logs);
        var subscription = NewId("sub");
        var account = await SubscriberAsync(subscription);

        var (status, eventId) = await SendAsync(host, "subscription.updated", "Hibernating", subscription,
            account.PublicId);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(CustomerAccountStatuses.Active, (await ReloadAsync(account)).Status);
        Assert.False((await RecordedAsync(eventId)).Applied);
        Assert.Contains(logs.Entries, entry => entry.Level == LogLevel.Warning);
    }

    [FunctionalFact]
    public async Task GivenBadSignature_WhenReceived_Then401()
    {
        using var host = StartHost();
        var eventId = NewId("evt");
        var body = MonetaPayloads.Subscription("subscription.updated", "Active", NewId("sub"), "price_growth_m", null,
            DateTimeOffset.UtcNow, eventId);
        var forged = MonetaSigner.Sign(body, "whsec_b3RoZXItYXBwLXNlY3JldA==", DateTimeOffset.UtcNow, eventId);

        var (status, _) = await PostAsync(host, body, eventId, forged);

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        await using var context = db.CreateContext();
        Assert.False(await context.BillingEvents.AnyAsync(x => x.ProviderEventId == eventId));
    }

    [FunctionalFact]
    public async Task GivenMalformedBody_WhenSigned_Then400()
    {
        using var host = StartHost();
        const string body = """{"id":"evt_malformed","type":"subscription.updated"}""";

        var (status, _) = await PostAsync(host, body, "evt_malformed");

        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [FunctionalFact]
    public async Task GivenPaddleRoute_WhenReceived_Then404()
    {
        using var host = StartHost();
        var eventId = NewId("evt");
        var body = MonetaPayloads.Subscription("subscription.updated", "Active", NewId("sub"), "price_growth_m", null,
            DateTimeOffset.UtcNow, eventId);

        var (status, _) = await PostAsync(host, body, eventId, route: "/api/billing/paddle/webhook");

        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [FunctionalFact]
    public async Task GivenBillEvent_WhenReceived_ThenRecordedNotApplied()
    {
        using var host = StartHost();
        var eventId = NewId("evt");
        var body = JsonSerializer.Serialize(new
        {
            id = eventId,
            type = "bill.paid",
            createdAt = DateTimeOffset.UtcNow.ToString("O"),
            data = new { id = NewId("bill"), total = 4900, currency = "BRL" }
        });

        var (status, _) = await PostAsync(host, body, eventId);

        Assert.Equal(HttpStatusCode.OK, status);
        var recorded = await RecordedAsync(eventId);
        Assert.Equal("bill.paid", recorded.EventType);
        Assert.False(recorded.Applied);
        Assert.Null(recorded.CustomerAccountId);
    }
}
