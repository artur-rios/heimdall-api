using System.Net;
using System.Text;
using System.Text.Json;
using ArturRios.Billing;
using ArturRios.Heimdall.Command.Billing;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Data.Persistence;
using ArturRios.Heimdall.Domain.Billing;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using BillingCycles = ArturRios.Heimdall.Domain.Enums.BillingCycles;
using DomainState = ArturRios.Heimdall.Domain.Enums.SubscriptionStates;
using SubscriptionStates = ArturRios.Billing.SubscriptionStates;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for POST /api/billing/{provider}/webhook (UC-79, FR-BI-17): the provider's events move a customer
// account between NoPlan, Active and PastDue. FakeBillingProvider hands the handler neutral events, so these tests
// pin what Heimdall does with an event once its provider has read it: record it once, resolve and lock the account,
// refuse what is old, foreign or of an unknown plan, and apply the rest. No test reaches a provider.
[Collection(nameof(FunctionalCollection))]
public class BillingWebhookTests(PostgresFixture db)
{
    private const string Route = "/api/billing/fake/webhook";

    private static readonly DateTime s_periodEnd = new(2027, 12, 5, 10, 0, 0, DateTimeKind.Utc);

    private static WebApiHost<Program> StartHost(
        FakeBillingProvider fake, bool billingOn = true, TimeProvider? clock = null,
        RecordingLogger<ReceiveBillingEventCommandHandler>? logs = null)
    {
        var options = new WebApiHostOptions
        {
            EnvironmentName = "local",
            TimeProvider = clock,
            ConfigureServices = services =>
            {
                services.AddSingleton<IBillingProvider>(fake);

                if (logs is not null)
                {
                    services.AddSingleton<ILogger<ReceiveBillingEventCommandHandler>>(logs);
                }
            }
        };

        return WebApiHost<Program>.Start(billingOn ? options.Enable() : options);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(
        WebApiHost<Program> host, string route = Route, string body = """{"any":"body"}""",
        string mediaType = "application/json", IReadOnlyDictionary<string, string>? headers = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, route)
        {
            Content = new StringContent(body, Encoding.UTF8, mediaType)
        };

        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        var response = await host.Client.SendAsync(request);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        return (response.StatusCode, document.RootElement.Clone());
    }

    private static string[] Errors(JsonElement body) =>
        [.. body.GetProperty("errors").EnumerateArray().Select(x => x.GetString()!)];

    private static string[] Messages(JsonElement body) =>
        [.. body.GetProperty("messages").EnumerateArray().Select(x => x.GetString()!)];

    private static string NewId(string prefix) => $"{prefix}_{Guid.NewGuid():N}";

    private static BillingProviderEvent Event(
        SubscriptionStates state, string subscriptionId, Guid? accountId, DateTime occurredAt,
        string? planCode = "growth", BillingCycles cycle = BillingCycles.Yearly, string? eventId = null) =>
        new(eventId ?? NewId("evt"), "subscription.updated", occurredAt,
            new ProviderSubscription
            {
                Id = subscriptionId,
                CustomerId = "ctm_webhook",
                State = state,
                RawStatus = state.ToString(),
                PlanCode = planCode,
                Cycle = cycle.ToBilling(),
                Quantity = 1,
                PeriodEndsAt = s_periodEnd,
                Reference = accountId?.ToString()
            });

    private static WebhookReading Reading(BillingProviderEvent providerEvent) => new WebhookReading.Event(providerEvent);

    private async Task<CustomerAccount> AccountAsync(
        CustomerAccountStatuses status, long? planId, string? subscriptionId = null, DateTime? lastEventAt = null,
        string provider = BillingOptions.FakeProvider)
    {
        var account = await CustomerSeeds.AccountAsync(db, planId, status);
        await using var context = db.CreateContext();
        context.Attach(account);
        account.BillingSubscriptionId = subscriptionId;
        account.BillingCustomerId = subscriptionId is null ? null : "ctm_webhook";
        account.BillingProvider = subscriptionId is null ? null : provider;
        account.BillingCycle = subscriptionId is null ? null : BillingCycles.Monthly;
        account.LastBillingEventAt = lastEventAt;
        await context.SaveChangesAsync();

        return account;
    }

    private async Task<CustomerAccount> ReadAccountAsync(long id)
    {
        await using var context = db.CreateContext();

        return await context.CustomerAccounts.AsNoTracking().SingleAsync(x => x.Id == id);
    }

    private async Task<List<BillingEvent>> ReadEventsAsync(params string[] eventIds)
    {
        await using var context = db.CreateContext();

        return await context.BillingEvents.AsNoTracking()
            .Where(x => eventIds.Contains(x.ProviderEventId))
            .OrderBy(x => x.OccurredAt)
            .ToListAsync();
    }

    private async Task<int> CountEventsAsync()
    {
        await using var context = db.CreateContext();

        return await context.BillingEvents.CountAsync();
    }

    private async Task<List<string>> StatusChangesAsync(Guid accountId)
    {
        await using var context = db.CreateContext();

        return await context.AuditLogs.AsNoTracking()
            .Where(x => x.TargetId == accountId && x.Action.StartsWith("CustomerAccountStatusChanged:"))
            .Select(x => x.Action)
            .ToListAsync();
    }

    [FunctionalFact]
    public async Task GivenANoPlanAccount_WhenAnActiveSubscriptionArrives_ThenActiveOnThePlanWithItsCycleAndPeriod()
    {
        var account = await AccountAsync(CustomerAccountStatuses.NoPlan, null);
        var subscription = NewId("sub");
        var occurredAt = new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);
        var providerEvent = Event(SubscriptionStates.Active, subscription, account.PublicId, occurredAt);
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        using var host = StartHost(fake);

        var (status, body) = await PostAsync(host);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal([BillingMessages.EventReceived], Messages(body));
        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(CustomerAccountStatuses.Active, stored.Status);
        Assert.Equal(Plan.GrowthId, stored.PlanId);
        Assert.Equal(BillingCycles.Yearly, stored.BillingCycle);
        Assert.Equal(s_periodEnd, stored.CurrentPeriodEndsAt);
        Assert.Equal(subscription, stored.BillingSubscriptionId);
        Assert.Equal("ctm_webhook", stored.BillingCustomerId);
        Assert.Equal(occurredAt, stored.LastBillingEventAt);
        var recorded = Assert.Single(await ReadEventsAsync(providerEvent.EventId));
        Assert.Equal("fake", recorded.Provider);
        Assert.Equal("subscription.updated", recorded.EventType);
        Assert.Equal(occurredAt, recorded.OccurredAt);
        Assert.Equal(account.Id, recorded.CustomerAccountId);
        Assert.True(recorded.Applied);
        Assert.True(recorded.ReceivedAt > DateTime.UtcNow.AddMinutes(-5));
    }

    [FunctionalFact]
    public async Task GivenAPendingCheckout_WhenItsSubscriptionArrives_ThenTheCheckoutIsForgotten()
    {
        // Given — the checkout UC-76 remembered (AF-76j), paid, and its subscription's event
        var account = await AccountAsync(CustomerAccountStatuses.NoPlan, null);
        await using (var context = db.CreateContext())
        {
            context.Attach(account);
            account.RecordCheckout(BillingOptions.FakeProvider, "txn_paid", DateTime.UtcNow);
            await context.SaveChangesAsync();
        }

        var providerEvent = Event(SubscriptionStates.Active, NewId("sub"), account.PublicId,
            new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc));
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        using var host = StartHost(fake);

        // When
        var (status, _) = await PostAsync(host);

        // Then — nothing is left to guard: a later checkout is refused by the subscription itself (AF-76d)
        Assert.Equal(HttpStatusCode.OK, status);
        var stored = await ReadAccountAsync(account.Id);
        Assert.Null(stored.PendingCheckoutId);
        Assert.Null(stored.PendingCheckoutProvider);
    }

    [FunctionalFact]
    public async Task GivenASuspendedAccount_WhenAPastDueEventArrives_ThenNothingChangesAndCheckoutIsAllowed()
    {
        // Given — suspended by the pass, which canceled and forgot its subscription; the canceled event was lost
        var canceled = NewId("sub");
        var lastEventAt = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var account = await AccountAsync(CustomerAccountStatuses.Suspended, Plan.StarterId, lastEventAt: lastEventAt);
        var suspendedAt = new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);
        await using (var context = db.CreateContext())
        {
            context.Attach(account);
            account.SuspendedAt = suspendedAt;
            account.DeletionDueAt = suspendedAt.AddDays(90);
            account.LapseCause = LapseCauses.PaymentFailed;
            await context.SaveChangesAsync();
        }

        var providerEvent = Event(SubscriptionStates.PastDue, canceled, account.PublicId,
            new DateTime(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc), planCode: "starter");
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        var logs = new RecordingLogger<ReceiveBillingEventCommandHandler>();
        using var host = StartHost(fake, logs: logs);

        // When — the canceled subscription's late past-due event
        var (status, _) = await PostAsync(host);

        // Then — recorded, not applied: the subscription is not re-attached and the suspension is untouched
        Assert.Equal(HttpStatusCode.OK, status);
        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(CustomerAccountStatuses.Suspended, stored.Status);
        Assert.Null(stored.BillingSubscriptionId);
        Assert.Null(stored.BillingProvider);
        Assert.Equal(suspendedAt, stored.SuspendedAt);
        Assert.Equal(suspendedAt.AddDays(90), stored.DeletionDueAt);
        Assert.Null(stored.GraceEndsAt);
        Assert.Equal(lastEventAt, stored.LastBillingEventAt);
        Assert.False(Assert.Single(await ReadEventsAsync(providerEvent.EventId)).Applied);
        Assert.Empty(await StatusChangesAsync(account.PublicId));

        // Then — a past-due subscription on a suspended account is not the pass's own cancel: a Warning
        Assert.Single(logs.Entries, x => x.Level == LogLevel.Warning && x.Message.Contains(providerEvent.EventId));

        // Then — the holder may still check out, to pay and be restored
        var holder = await CustomerSeeds.HolderAsync(db, account);
        var (checkout, body) = await PostAsync(
            host, "/api/customer-account/checkout", """{"plan":"starter","cycle":"monthly"}""",
            headers: new Dictionary<string, string>
            {
                ["Authorization"] = $"Bearer {TestTokens.For(holder.PublicId, (int)Roles.ScopeAdmin)}"
            });
        Assert.Equal(HttpStatusCode.OK, checkout);
        Assert.DoesNotContain(CustomerAccountMessages.SubscriptionExists, Errors(body));
    }

    // Ruling AD: a grant made while billing was off kept the subscription the account still had (ruling AC). When billing
    // is back on with that provider, its past-due event must not put the granted account in grace, or the pass would
    // later cancel it and suspend the account, undoing the grant.
    [FunctionalFact]
    public async Task GivenAGrantInForceWithASubscription_WhenAPastDueEventArrives_ThenRecordedNotAppliedWithAWarning()
    {
        // Given
        var subscription = NewId("sub");
        var lastEventAt = DateTime.UtcNow.AddDays(-3);
        var account = await AccountAsync(CustomerAccountStatuses.Active, Plan.GrowthId, subscription, lastEventAt);
        await using (var context = db.CreateContext())
        {
            context.Attach(account);
            account.IsComplimentary = true;
            account.ComplimentaryUntil = DateTime.UtcNow.AddMonths(1);
            await context.SaveChangesAsync();
        }

        var providerEvent = Event(SubscriptionStates.PastDue, subscription, account.PublicId, DateTime.UtcNow.AddMinutes(-1));
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        var logs = new RecordingLogger<ReceiveBillingEventCommandHandler>();
        using var host = StartHost(fake, logs: logs);

        // When
        var (status, body) = await PostAsync(host);

        // Then — answered as received, recorded, not applied: the grant stands and no grace starts
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains(BillingMessages.EventReceived, Messages(body));
        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(CustomerAccountStatuses.Active, stored.Status);
        Assert.True(stored.IsComplimentary);
        Assert.Equal(Plan.GrowthId, stored.PlanId);
        Assert.Null(stored.GraceEndsAt);
        Assert.Null(stored.LapseCause);
        Assert.Equal(subscription, stored.BillingSubscriptionId);
        Assert.Equal(lastEventAt, stored.LastBillingEventAt!.Value, TimeSpan.FromMilliseconds(1));
        Assert.False(Assert.Single(await ReadEventsAsync(providerEvent.EventId)).Applied);
        Assert.Empty(await StatusChangesAsync(account.PublicId));

        // and the operator is told which subscription to cancel at the provider
        var warning = Assert.Single(logs.Entries,
            x => x.Level == LogLevel.Warning && x.Message.Contains(providerEvent.EventId));
        Assert.Contains(account.PublicId.ToString(), warning.Message);
        Assert.Contains(subscription, warning.Message);
    }

    [FunctionalFact]
    public async Task GivenASuspendedAccount_WhenThePassesOwnCancelComesBack_ThenItIsRecordedAtInformation()
    {
        // Given — suspended by the pass, which canceled and forgot its subscription
        var canceled = NewId("sub");
        var account = await AccountAsync(CustomerAccountStatuses.Suspended, Plan.StarterId);
        var suspendedAt = new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);
        await using (var context = db.CreateContext())
        {
            context.Attach(account);
            account.SuspendedAt = suspendedAt;
            account.DeletionDueAt = suspendedAt.AddDays(90);
            account.LapseCause = LapseCauses.PaymentFailed;
            await context.SaveChangesAsync();
        }

        var providerEvent = Event(SubscriptionStates.Canceled, canceled, account.PublicId,
            new DateTime(2026, 12, 2, 10, 0, 1, DateTimeKind.Utc), planCode: "starter");
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        var logs = new RecordingLogger<ReceiveBillingEventCommandHandler>();
        using var host = StartHost(fake, logs: logs);

        // When — the provider's canceled event for the subscription the pass just canceled
        var (status, _) = await PostAsync(host);

        // Then — recorded, not applied, and nothing to warn of: it comes back on nearly every suspension
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(CustomerAccountStatuses.Suspended, (await ReadAccountAsync(account.Id)).Status);
        Assert.False(Assert.Single(await ReadEventsAsync(providerEvent.EventId)).Applied);
        Assert.DoesNotContain(logs.Entries,
            x => x.Level >= LogLevel.Warning && x.Message.Contains(providerEvent.EventId));
        Assert.Single(logs.Entries, x => x.Level == LogLevel.Information
                                         && x.Message.Contains(providerEvent.EventId)
                                         && x.Message.Contains("recorded, not applied"));
    }

    [FunctionalFact]
    public async Task GivenASuspendedAccountHoldingAnotherProvidersSubscription_WhenAnEndingArrives_ThenRecordedNotApplied()
    {
        // Given — suspended while a provider no longer configured held its subscription, so no countdown runs
        var lastEventAt = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var retired = NewId("sub");
        var account = await AccountAsync(CustomerAccountStatuses.Suspended, Plan.StarterId, retired, provider: "retired",
            lastEventAt: lastEventAt);
        await using (var context = db.CreateContext())
        {
            context.Attach(account);
            account.SuspendedAt = new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);
            await context.SaveChangesAsync();
        }

        var providerEvent = Event(SubscriptionStates.Canceled, NewId("sub"), account.PublicId,
            new DateTime(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc), planCode: "starter");
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        using var host = StartHost(fake);

        // When — the configured provider ends a subscription the account doesn't hold
        var (status, _) = await PostAsync(host);

        // Then — the account takes nothing from it, so the event is not applied and does not move its ordering time
        Assert.Equal(HttpStatusCode.OK, status);
        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(CustomerAccountStatuses.Suspended, stored.Status);
        Assert.Equal(retired, stored.BillingSubscriptionId);
        Assert.Null(stored.DeletionDueAt);
        Assert.Equal(lastEventAt, stored.LastBillingEventAt);
        Assert.False(Assert.Single(await ReadEventsAsync(providerEvent.EventId)).Applied);
    }

    [FunctionalFact]
    public async Task GivenAPendingCheckoutAndNoSubscription_WhenAnEndingArrives_ThenTheCheckoutIsForgottenAndNoGraceStarts()
    {
        // Given — the checkout UC-76 remembered (AF-76j), whose subscription ended before any activation reached us
        var account = await AccountWithPendingCheckoutAsync();
        var providerEvent = Event(SubscriptionStates.Canceled, NewId("sub"), account.PublicId,
            new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc), planCode: "starter");
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        using var host = StartHost(fake);

        // When
        var (status, _) = await PostAsync(host);

        // Then — the checkout is settled, so the customer may check out again; an account with no plan has no grace
        Assert.Equal(HttpStatusCode.OK, status);
        var stored = await ReadAccountAsync(account.Id);
        Assert.Null(stored.PendingCheckoutId);
        Assert.Equal(CustomerAccountStatuses.NoPlan, stored.Status);
        Assert.Null(stored.GraceEndsAt);
        Assert.Null(stored.BillingSubscriptionId);
    }

    private async Task<CustomerAccount> AccountWithPendingCheckoutAsync()
    {
        var account = await AccountAsync(CustomerAccountStatuses.NoPlan, null);
        await using var context = db.CreateContext();
        context.Attach(account);
        account.RecordCheckout(BillingOptions.FakeProvider, "txn_paid", DateTime.UtcNow);
        await context.SaveChangesAsync();

        return account;
    }

    [FunctionalFact]
    public async Task GivenAPendingCheckout_WhenAnActivationOnAnUnknownPriceIsRecorded_ThenTheCheckoutIsKept()
    {
        // Given — paid on a price the settings don't know (AF-79h): the payment is still being sorted out
        var account = await AccountWithPendingCheckoutAsync();
        var providerEvent = Event(SubscriptionStates.Active, NewId("sub"), account.PublicId,
            new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc), planCode: "enterprise");
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        using var host = StartHost(fake);

        // When
        var (status, _) = await PostAsync(host);

        // Then — a new checkout is still refused as being confirmed (AF-76j)
        Assert.Equal(HttpStatusCode.OK, status);
        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal("txn_paid", stored.PendingCheckoutId);
        Assert.Equal(CustomerAccountStatuses.NoPlan, stored.Status);
    }

    [FunctionalFact]
    public async Task GivenAPendingCheckout_WhenItsSubscriptionEndsOnAnUnknownPrice_ThenTheCheckoutIsForgotten()
    {
        // Given — the operator canceled and refunded the AF-79h subscription; its end still names the unknown price
        var account = await AccountWithPendingCheckoutAsync();
        var providerEvent = Event(SubscriptionStates.Canceled, NewId("sub"), account.PublicId,
            new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc), planCode: "enterprise");
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        using var host = StartHost(fake);

        // When
        var (status, _) = await PostAsync(host);

        // Then — the customer may check out again; nothing else of the account moves
        Assert.Equal(HttpStatusCode.OK, status);
        var stored = await ReadAccountAsync(account.Id);
        Assert.Null(stored.PendingCheckoutId);
        Assert.Null(stored.PendingCheckoutProvider);
        Assert.Equal(CustomerAccountStatuses.NoPlan, stored.Status);
        Assert.Null(stored.PlanId);
        Assert.Null(stored.BillingSubscriptionId);
    }

    [FunctionalFact]
    public async Task GivenActive_WhenPastDueArrives_ThenPastDueWithoutGrace()
    {
        var subscription = NewId("sub");
        var account = await AccountAsync(CustomerAccountStatuses.Active, Plan.StarterId, subscription);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
        var providerEvent = Event(SubscriptionStates.PastDue, subscription, account.PublicId,
            new DateTime(2026, 12, 5, 11, 0, 0, DateTimeKind.Utc), "starter", BillingCycles.Monthly);
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        using var host = StartHost(fake, clock: clock);

        var (status, _) = await PostAsync(host);

        Assert.Equal(HttpStatusCode.OK, status);
        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(CustomerAccountStatuses.PastDue, stored.Status);
        Assert.Null(stored.GraceEndsAt);
        Assert.Equal(LapseCauses.PaymentFailed, stored.LapseCause);
        Assert.Equal(Plan.StarterId, stored.PlanId);
        Assert.Equal(subscription, stored.BillingSubscriptionId);
        var recorded = Assert.Single(await ReadEventsAsync(providerEvent.EventId));
        Assert.Equal(clock.GetUtcNow().UtcDateTime, recorded.ReceivedAt);
    }

    [FunctionalFact]
    public async Task GivenActivePaid_WhenEndedArrives_ThenPastDueAndTheSubscriptionIsForgotten()
    {
        var subscription = NewId("sub");
        var account = await AccountAsync(CustomerAccountStatuses.Active, Plan.StarterId, subscription);
        var providerEvent = Event(SubscriptionStates.Canceled, subscription, account.PublicId, DateTime.UtcNow,
            "starter", BillingCycles.Monthly);
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        using var host = StartHost(fake);

        var (status, _) = await PostAsync(host);

        Assert.Equal(HttpStatusCode.OK, status);
        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(CustomerAccountStatuses.PastDue, stored.Status);
        Assert.Null(stored.BillingSubscriptionId);
        Assert.NotNull(stored.GraceEndsAt);
        Assert.True(Assert.Single(await ReadEventsAsync(providerEvent.EventId)).Applied);
    }

    [FunctionalFact]
    public async Task GivenTheSameEventTwice_WhenReceived_ThenAppliedOnceAndBothAnswered200()
    {
        var account = await AccountAsync(CustomerAccountStatuses.NoPlan, null);
        var providerEvent = Event(SubscriptionStates.Active, NewId("sub"), account.PublicId, DateTime.UtcNow);
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        using var host = StartHost(fake);

        var first = await PostAsync(host);
        var second = await PostAsync(host);

        Assert.Equal(HttpStatusCode.OK, first.Status);
        Assert.Equal(HttpStatusCode.OK, second.Status);
        Assert.Equal([BillingMessages.EventReceived], Messages(second.Body));
        Assert.True(Assert.Single(await ReadEventsAsync(providerEvent.EventId)).Applied);
        Assert.Equal(["CustomerAccountStatusChanged:noPlan->active"], await StatusChangesAsync(account.PublicId));
    }

    [FunctionalFact]
    public async Task GivenAnAppliedActiveEvent_WhenAnOlderPastDueArrives_ThenRecordedButNotApplied()
    {
        var subscription = NewId("sub");
        var account = await AccountAsync(CustomerAccountStatuses.NoPlan, null);
        var newer = new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);
        var active = Event(SubscriptionStates.Active, subscription, account.PublicId, newer);
        var pastDue = Event(SubscriptionStates.PastDue, subscription, account.PublicId, newer.AddMinutes(-1));
        var fake = new FakeBillingProvider { WebhookResult = Reading(active) };
        using var host = StartHost(fake);

        await PostAsync(host);
        fake.WebhookResult = Reading(pastDue);
        var (status, _) = await PostAsync(host);

        Assert.Equal(HttpStatusCode.OK, status);
        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(CustomerAccountStatuses.Active, stored.Status);
        Assert.Null(stored.GraceEndsAt);
        Assert.Equal(newer, stored.LastBillingEventAt);
        var events = await ReadEventsAsync(active.EventId, pastDue.EventId);
        Assert.Equal([false, true], events.Select(x => x.Applied));
        Assert.All(events, x => Assert.Equal(account.Id, x.CustomerAccountId));
    }

    [FunctionalFact]
    public async Task GivenTheSameTimeAsTheLastApplied_WhenAnEventArrives_ThenItIsApplied()
    {
        var subscription = NewId("sub");
        var at = new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);
        var account = await AccountAsync(CustomerAccountStatuses.Active, Plan.StarterId, subscription, at);
        var providerEvent = Event(SubscriptionStates.PastDue, subscription, account.PublicId, at);
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        using var host = StartHost(fake);

        await PostAsync(host);

        Assert.Equal(CustomerAccountStatuses.PastDue, (await ReadAccountAsync(account.Id)).Status);
        Assert.True(Assert.Single(await ReadEventsAsync(providerEvent.EventId)).Applied);
    }

    [FunctionalFact]
    public async Task GivenAnAccountWithASubscription_WhenAnotherSubscriptionsEventArrives_ThenItIsNotApplied()
    {
        var mine = NewId("sub");
        var account = await AccountAsync(CustomerAccountStatuses.Active, Plan.StarterId, mine);
        var providerEvent = Event(SubscriptionStates.Active, NewId("sub"), account.PublicId, DateTime.UtcNow, "scale");
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        using var host = StartHost(fake);

        var (status, body) = await PostAsync(host);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal([BillingMessages.EventReceived], Messages(body));
        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(mine, stored.BillingSubscriptionId);
        Assert.Equal(Plan.StarterId, stored.PlanId);
        Assert.Equal(BillingCycles.Monthly, stored.BillingCycle);
        Assert.Null(stored.LastBillingEventAt);
        var recorded = Assert.Single(await ReadEventsAsync(providerEvent.EventId));
        Assert.False(recorded.Applied);
        Assert.Equal(account.Id, recorded.CustomerAccountId);
    }

    [FunctionalFact]
    public async Task GivenAnAccountHoldingAnotherProvidersSubscription_WhenTheConfiguredProvidersEventArrives_ThenItIsAttached()
    {
        // Given an account whose subscription a provider no longer configured gave
        var retired = NewId("sub");
        var account = await AccountAsync(CustomerAccountStatuses.Active, Plan.StarterId, retired, provider: "retired");
        var subscription = NewId("sub");
        var providerEvent = Event(SubscriptionStates.Active, subscription, account.PublicId, DateTime.UtcNow, "scale");
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        using var host = StartHost(fake);

        // When
        var (status, _) = await PostAsync(host);

        // Then — the old provider's id is not this provider's: the new subscription is the account's now
        Assert.Equal(HttpStatusCode.OK, status);
        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(subscription, stored.BillingSubscriptionId);
        Assert.Equal("fake", stored.BillingProvider);
        Assert.Equal("ctm_webhook", stored.BillingCustomerId);
        Assert.Equal(Plan.ScaleId, stored.PlanId);
        Assert.True(Assert.Single(await ReadEventsAsync(providerEvent.EventId)).Applied);
    }

    [FunctionalFact]
    public async Task GivenAnAccountHoldingAnIdAnotherProviderGave_WhenAnEventNamesOnlyThatId_ThenNoAccountIsFound()
    {
        // Given an account whose subscription id a provider no longer configured gave
        var retired = NewId("sub");
        var other = await AccountAsync(CustomerAccountStatuses.Active, Plan.StarterId, retired, provider: "retired");
        var providerEvent = Event(SubscriptionStates.PastDue, retired, null, DateTime.UtcNow);
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        using var host = StartHost(fake);

        // When the configured provider's event names the same id, and no account
        var (status, _) = await PostAsync(host);

        // Then — the id means nothing to this provider: recorded without an account, and that account is untouched
        Assert.Equal(HttpStatusCode.OK, status);
        var recorded = Assert.Single(await ReadEventsAsync(providerEvent.EventId));
        Assert.Null(recorded.CustomerAccountId);
        Assert.False(recorded.Applied);
        Assert.Equal(CustomerAccountStatuses.Active, (await ReadAccountAsync(other.Id)).Status);
    }

    [FunctionalFact]
    public async Task GivenASubscriptionHeldByAnotherAccount_WhenItsEventNamesThisAccount_ThenItIsNotApplied()
    {
        var theirs = NewId("sub");
        var other = await AccountAsync(CustomerAccountStatuses.Active, Plan.StarterId, theirs);
        var account = await AccountAsync(CustomerAccountStatuses.NoPlan, null);
        var providerEvent = Event(SubscriptionStates.Active, theirs, account.PublicId, DateTime.UtcNow, "scale");
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        using var host = StartHost(fake);

        var (status, _) = await PostAsync(host);

        Assert.Equal(HttpStatusCode.OK, status);
        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(CustomerAccountStatuses.NoPlan, stored.Status);
        Assert.Null(stored.BillingSubscriptionId);
        Assert.Null(stored.PlanId);
        var untouched = await ReadAccountAsync(other.Id);
        Assert.Equal(Plan.StarterId, untouched.PlanId);
        Assert.Equal(theirs, untouched.BillingSubscriptionId);
        Assert.False(Assert.Single(await ReadEventsAsync(providerEvent.EventId)).Applied);
    }

    [FunctionalTheory]
    [InlineData(null)]
    [InlineData("platinum")]
    public async Task GivenNoSubscription_WhenAnActiveEventWithAnUnknownPlanArrives_ThenRecordedButNotApplied(
        string? planCode)
    {
        // A first attach needs a plan to put the account on: with none known, nothing is changed.
        var account = await AccountAsync(CustomerAccountStatuses.Active, Plan.StarterId);
        var providerEvent = Event(SubscriptionStates.Active, NewId("sub"), account.PublicId, DateTime.UtcNow, planCode);
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        using var host = StartHost(fake);

        var (status, _) = await PostAsync(host);

        Assert.Equal(HttpStatusCode.OK, status);
        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(CustomerAccountStatuses.Active, stored.Status);
        Assert.Equal(Plan.StarterId, stored.PlanId);
        Assert.Null(stored.BillingSubscriptionId);
        Assert.Null(stored.BillingCycle);
        Assert.Null(stored.LastBillingEventAt);
        Assert.False(Assert.Single(await ReadEventsAsync(providerEvent.EventId)).Applied);
    }

    [FunctionalTheory]
    [InlineData(null)]
    [InlineData("platinum")]
    public async Task GivenASubscriberOnAnUnconfiguredPrice_WhenPastDueArrives_ThenPastDueAndThePlanIsKept(
        string? planCode)
    {
        var subscription = NewId("sub");
        var account = await AccountAsync(CustomerAccountStatuses.Active, Plan.StarterId, subscription);
        var providerEvent = Event(SubscriptionStates.PastDue, subscription, account.PublicId, DateTime.UtcNow, planCode);
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        using var host = StartHost(fake);

        var (status, _) = await PostAsync(host);

        Assert.Equal(HttpStatusCode.OK, status);
        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(CustomerAccountStatuses.PastDue, stored.Status);
        Assert.Null(stored.GraceEndsAt);
        Assert.Equal(Plan.StarterId, stored.PlanId);
        Assert.Equal(BillingCycles.Monthly, stored.BillingCycle);
        Assert.Equal(subscription, stored.BillingSubscriptionId);
        Assert.True(Assert.Single(await ReadEventsAsync(providerEvent.EventId)).Applied);
    }

    [FunctionalFact]
    public async Task GivenASubscriberOnAnUnconfiguredPrice_WhenEndedArrives_ThenTheSubscriptionIsReleased()
    {
        var subscription = NewId("sub");
        var account = await AccountAsync(CustomerAccountStatuses.Active, Plan.StarterId, subscription);
        var providerEvent = Event(SubscriptionStates.Canceled, subscription, account.PublicId, DateTime.UtcNow, null);
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        using var host = StartHost(fake);

        var (status, _) = await PostAsync(host);

        Assert.Equal(HttpStatusCode.OK, status);
        var stored = await ReadAccountAsync(account.Id);
        Assert.Null(stored.BillingSubscriptionId);
        Assert.Equal(CustomerAccountStatuses.PastDue, stored.Status);
        Assert.Equal(Plan.StarterId, stored.PlanId);
        Assert.True(Assert.Single(await ReadEventsAsync(providerEvent.EventId)).Applied);
    }

    [FunctionalFact]
    public async Task GivenASubscriberOnAnUnconfiguredPrice_WhenARenewalArrives_ThenThePeriodMovesAndThePlanIsKept()
    {
        var subscription = NewId("sub");
        var account = await AccountAsync(CustomerAccountStatuses.Active, Plan.StarterId, subscription);
        var nextPeriodEnd = new DateTime(2028, 1, 5, 10, 0, 0, DateTimeKind.Utc);
        var occurredAt = new DateTime(2027, 12, 5, 10, 0, 0, DateTimeKind.Utc);
        var providerEvent = new BillingProviderEvent(NewId("evt"), "subscription.updated", occurredAt,
            TestBilling.Subscription(subscription, "ctm_webhook", SubscriptionStates.Active, "platinum",
                BillingCycles.Yearly, nextPeriodEnd, account.PublicId));
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        using var host = StartHost(fake);

        var (status, _) = await PostAsync(host);

        Assert.Equal(HttpStatusCode.OK, status);
        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(CustomerAccountStatuses.Active, stored.Status);
        Assert.Equal(nextPeriodEnd, stored.CurrentPeriodEndsAt);
        Assert.Equal(Plan.StarterId, stored.PlanId);
        Assert.Equal(BillingCycles.Monthly, stored.BillingCycle);
        Assert.Equal(occurredAt, stored.LastBillingEventAt);
        Assert.True(Assert.Single(await ReadEventsAsync(providerEvent.EventId)).Applied);
    }

    [FunctionalFact]
    public async Task GivenNoAccountId_WhenAnEventForAKnownSubscriptionArrives_ThenTheAccountIsFoundBySubscription()
    {
        var subscription = NewId("sub");
        var account = await AccountAsync(CustomerAccountStatuses.Active, Plan.StarterId, subscription);
        var providerEvent = Event(SubscriptionStates.PastDue, subscription, null, DateTime.UtcNow, "starter",
            BillingCycles.Monthly);
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        using var host = StartHost(fake);

        var (status, _) = await PostAsync(host);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(CustomerAccountStatuses.PastDue, (await ReadAccountAsync(account.Id)).Status);
        var recorded = Assert.Single(await ReadEventsAsync(providerEvent.EventId));
        Assert.Equal(account.Id, recorded.CustomerAccountId);
        Assert.True(recorded.Applied);
    }

    [FunctionalFact]
    public async Task GivenAnUnknownAccount_WhenAnEventArrives_ThenRecordedWithoutAccountAnd200()
    {
        var providerEvent = Event(SubscriptionStates.Active, NewId("sub"), Guid.NewGuid(), DateTime.UtcNow);
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        using var host = StartHost(fake);

        var (status, body) = await PostAsync(host);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal([BillingMessages.EventReceived], Messages(body));
        var recorded = Assert.Single(await ReadEventsAsync(providerEvent.EventId));
        Assert.Null(recorded.CustomerAccountId);
        Assert.False(recorded.Applied);
    }

    [FunctionalFact]
    public async Task GivenAnEventWithoutSubscription_WhenReceived_ThenRecordedWithoutAccountAnd200()
    {
        var providerEvent = new BillingProviderEvent(NewId("evt"), "transaction.completed", DateTime.UtcNow, null);
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        using var host = StartHost(fake);

        var (status, _) = await PostAsync(host);

        Assert.Equal(HttpStatusCode.OK, status);
        var recorded = Assert.Single(await ReadEventsAsync(providerEvent.EventId));
        Assert.Equal("transaction.completed", recorded.EventType);
        Assert.Null(recorded.CustomerAccountId);
        Assert.False(recorded.Applied);
    }

    [FunctionalFact]
    public async Task GivenAnInvalidReading_WhenReceived_Then401AndNothingIsRecorded()
    {
        var fake = new FakeBillingProvider { WebhookResult = WebhookReading.Invalid.Instance };
        using var host = StartHost(fake);
        var before = await CountEventsAsync();

        var (status, body) = await PostAsync(host);

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Equal([BillingMessages.InvalidSignature], Errors(body));
        Assert.Single(fake.Webhooks);
        Assert.Equal(before, await CountEventsAsync());
    }

    [FunctionalFact]
    public async Task GivenAnUnreadableReading_WhenReceived_Then400()
    {
        var fake = new FakeBillingProvider { WebhookResult = WebhookReading.Unreadable.Instance };
        using var host = StartHost(fake);
        var before = await CountEventsAsync();

        var (status, body) = await PostAsync(host);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal([BillingMessages.EventUnreadable], Errors(body));
        Assert.Equal(before, await CountEventsAsync());
    }

    [FunctionalFact]
    public async Task GivenAnotherProviderInTheRoute_WhenReceived_Then404()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);

        var (status, body) = await PostAsync(host, "/api/billing/other/webhook");

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal([BillingMessages.UnknownProvider], Errors(body));
        Assert.Empty(fake.Webhooks);
    }

    [FunctionalFact]
    public async Task GivenTheProviderNameInAnotherCase_WhenReceived_ThenTheProviderReadsIt()
    {
        var fake = new FakeBillingProvider { WebhookResult = WebhookReading.Invalid.Instance };
        using var host = StartHost(fake);

        var (status, _) = await PostAsync(host, "/api/billing/FAKE/webhook");

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Single(fake.Webhooks);
    }

    [FunctionalFact]
    public async Task GivenBillingOff_WhenReceived_Then503()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake, billingOn: false);
        var before = await CountEventsAsync();

        var (status, body) = await PostAsync(host);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal([CustomerAccountMessages.BillingUnavailable], Errors(body));
        Assert.Empty(fake.Webhooks);
        Assert.Equal(before, await CountEventsAsync());
    }

    [FunctionalFact]
    public async Task GivenARawBodyAndHeaders_WhenReceivedWithoutAToken_ThenTheProviderReadsThemUnchanged()
    {
        // Not JSON, not application/json, no bearer token: nothing ahead of the handler may refuse or reshape it.
        const string body = "ts=1;h1=abc\n  {\"é\": \"ü\"}  trailing";
        var fake = new FakeBillingProvider { WebhookResult = WebhookReading.Unreadable.Instance };
        using var host = StartHost(fake);

        var (status, _) = await PostAsync(host, body: body, mediaType: "text/plain",
            headers: new Dictionary<string, string> { ["X-Provider-Signature"] = "ts=1;h1=abc" });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var (headers, read) = Assert.Single(fake.Webhooks);
        Assert.Equal(body, read);
        Assert.Equal("ts=1;h1=abc", headers["x-provider-signature"]);
        Assert.Equal("ts=1;h1=abc", headers["X-PROVIDER-SIGNATURE"]);
    }

    [FunctionalFact]
    public async Task GivenATransition_WhenAudited_ThenAStatusChangedEntryNamesBothStatuses()
    {
        var subscription = NewId("sub");
        var account = await AccountAsync(CustomerAccountStatuses.Active, Plan.StarterId, subscription);
        var providerEvent = Event(SubscriptionStates.PastDue, subscription, account.PublicId, DateTime.UtcNow,
            "starter", BillingCycles.Monthly);
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        using var host = StartHost(fake);

        await PostAsync(host);

        await using var context = db.CreateContext();
        var entry = await context.AuditLogs.AsNoTracking().SingleAsync(
            a => a.Action == nameof(ReceiveBillingEventCommand) && a.TargetId == account.PublicId);
        Assert.True(entry.Succeeded);
        Assert.Equal(["CustomerAccountStatusChanged:active->pastDue"], await StatusChangesAsync(account.PublicId));
    }

    [FunctionalFact]
    public async Task GivenNoTransition_WhenAudited_ThenNoStatusChangedEntry()
    {
        var subscription = NewId("sub");
        var account = await AccountAsync(CustomerAccountStatuses.Active, Plan.StarterId, subscription);
        var providerEvent = Event(SubscriptionStates.Active, subscription, account.PublicId, DateTime.UtcNow);
        var fake = new FakeBillingProvider { WebhookResult = Reading(providerEvent) };
        using var host = StartHost(fake);

        await PostAsync(host);

        Assert.Equal(Plan.GrowthId, (await ReadAccountAsync(account.Id)).PlanId);
        await using var context = db.CreateContext();
        Assert.True(await context.AuditLogs.AnyAsync(
            a => a.Action == nameof(ReceiveBillingEventCommand) && a.TargetId == account.PublicId));
        Assert.Empty(await StatusChangesAsync(account.PublicId));
    }

    [FunctionalFact]
    public async Task GivenTwoEventsForOneAccountAtOnce_WhenReceived_ThenBothAreRecordedAndTheNewerWins()
    {
        // Given an account, a newer Active event held at its commit, and an older PastDue event for the same account
        var subscription = NewId("sub");
        var account = await AccountAsync(CustomerAccountStatuses.Active, Plan.StarterId, subscription);
        var newerAt = new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);
        var newer = Event(SubscriptionStates.Active, subscription, account.PublicId, newerAt);
        var older = Event(SubscriptionStates.PastDue, subscription, account.PublicId, newerAt.AddMinutes(-1));
        var beforeCommit = new PauseBeforeCommit();
        await using var first = Runtime(beforeCommit);
        await using var second = Runtime();
        var secondPid = await LockWaits.OpenAndGetPidAsync(second);

        // When the newer one applies and holds its commit while the older one arrives
        var firstRecord = Ledger(first).RecordAsync("fake", newer, Apply(newer), CancellationToken.None);
        await beforeCommit.Reached.WaitAsync(TimeSpan.FromSeconds(30));
        var secondRecord = Ledger(second).RecordAsync("fake", older, Apply(older), CancellationToken.None);
        var blocked = await LockWaits.WaitUntilBlockedOrDoneAsync(db, secondPid, secondRecord);
        beforeCommit.Resume();

        // Then the older one waited on the account's row, read what the newer one wrote, and was not applied
        Assert.True(blocked);
        Assert.Equal(LedgerOutcomes.Applied, (await firstRecord).Outcome);
        Assert.Equal(LedgerOutcomes.NotApplied, (await secondRecord).Outcome);
        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(CustomerAccountStatuses.Active, stored.Status);
        Assert.Equal(Plan.GrowthId, stored.PlanId);
        Assert.Equal(newerAt, stored.LastBillingEventAt);
        var events = await ReadEventsAsync(newer.EventId, older.EventId);
        Assert.Equal([false, true], events.Select(x => x.Applied));
    }

    [FunctionalFact]
    public async Task GivenTheSameEventTwiceAtOnce_WhenRecorded_ThenOnlyOneApplies()
    {
        var account = await AccountAsync(CustomerAccountStatuses.NoPlan, null);
        var providerEvent = Event(SubscriptionStates.Active, NewId("sub"), account.PublicId, DateTime.UtcNow);
        var beforeCommit = new PauseBeforeCommit();
        await using var first = Runtime(beforeCommit);
        await using var second = Runtime();
        var secondPid = await LockWaits.OpenAndGetPidAsync(second);

        var firstRecord = Ledger(first).RecordAsync("fake", providerEvent, Apply(providerEvent), CancellationToken.None);
        await beforeCommit.Reached.WaitAsync(TimeSpan.FromSeconds(30));
        var secondRecord = Ledger(second).RecordAsync("fake", providerEvent, Apply(providerEvent), CancellationToken.None);
        var blocked = await LockWaits.WaitUntilBlockedOrDoneAsync(db, secondPid, secondRecord);
        beforeCommit.Resume();

        Assert.True(blocked);
        Assert.Equal(LedgerOutcomes.Applied, (await firstRecord).Outcome);
        Assert.Equal(LedgerOutcomes.Duplicate, (await secondRecord).Outcome);
        Assert.True(Assert.Single(await ReadEventsAsync(providerEvent.EventId)).Applied);
    }

    private AppDbContext Runtime(params IInterceptor[] interceptors) =>
        PostgresFixture.CreateContext(db.RuntimeConnectionString, interceptors);

    private static BillingEventLedger Ledger(AppDbContext context) =>
        new(context, TimeProvider.System, NullLogger<BillingEventLedger>.Instance);

    private static Func<CustomerAccount, CancellationToken, Task<bool>> Apply(BillingProviderEvent providerEvent) =>
        (account, _) =>
    {
        var subscription = providerEvent.Subscription!;
        account.ApplySubscription(
            new SubscriptionSnapshot(subscription.Id, subscription.CustomerId,
                subscription.State == SubscriptionStates.Canceled ? DomainState.Ended
                : subscription.State == SubscriptionStates.PastDue ? DomainState.PastDue : DomainState.Active,
                Plan.SeededIds[subscription.PlanCode!], subscription.Cycle?.ToDomain(),
                subscription.PeriodEndsAt?.UtcDateTime, "fake"),
            DateTime.UtcNow, TimeSpan.FromDays(14), TimeSpan.FromDays(90));

        return Task.FromResult(true);
    };

    /// <summary>A clock the test sets: <c>Microsoft.Extensions.Time.Testing</c> is not referenced.</summary>
    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
