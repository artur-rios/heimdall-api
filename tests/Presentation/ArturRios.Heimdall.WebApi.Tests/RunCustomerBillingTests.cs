using System.Collections.Concurrent;
using System.Net;
using System.Text;
using ArturRios.Billing;
using ArturRios.Heimdall.Command.Auditing;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Data.Persistence;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Mediator.Command;
using ArturRios.Output;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using BillingCycles = ArturRios.Heimdall.Domain.Enums.BillingCycles;
using SubscriptionStates = ArturRios.Billing.SubscriptionStates;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for the customer billing pass (FR-BI-20, FR-BI-21, FR-BI-23, FR-BI-24): grants that ended start
// their grace, grace that ended suspends (cancel first, write second) or returns an unbilled account to NoPlan, a
// deletion that fell due deletes every billed scope once, and the notices of each stage, and "your plan is full", go
// out once, only the latest due. The pass is dispatched through the mediator with a clock the test sets, never
// waited for as a hosted service; no test reaches a provider or a mail server.
//
// The database is the suite's shared one, so the pass sees every account other tests left behind. The tests run
// far in the past (2001), where no other class's dates reach, so nothing of theirs is due and the accounts seeded
// here are the oldest due, first in every batch; and each test first retires what earlier tests of this class left
// due in that window (InitializeAsync). Not every step is dated, though: the grace notices (step 4) take any PastDue
// account still in its grace, other classes' leftovers included, and "your plan is full" any full Active account.
// So every test seeds fresh accounts of its own, and its assertions name them, never global counts.
[Collection(nameof(FunctionalCollection))]
public class RunCustomerBillingTests(PostgresFixture db) : IAsyncLifetime
{
    private static readonly DateTime s_now = new(2001, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>Every date a test of this class seeds or runs at is before it.</summary>
    private static readonly DateTime s_horizon = new(2003, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly TimeSpan s_grace = TimeSpan.FromDays(14);

    public async ValueTask InitializeAsync()
    {
        // What an earlier test of this class left due in the window is moved out of it, so this test's pass sees
        // only this test's accounts there.
        await using var context = db.CreateContext();
        await context.CustomerAccounts
            .Where(x => x.GraceEndsAt < s_horizon || (x.IsComplimentary && x.ComplimentaryUntil < s_horizon)
                                                  || x.SuspendedAt < s_horizon)
            .ExecuteUpdateAsync(set => set
                .SetProperty(x => x.Status, CustomerAccountStatuses.NoPlan)
                .SetProperty(x => x.IsComplimentary, false)
                .SetProperty(x => x.ComplimentaryUntil, (DateTime?)null)
                .SetProperty(x => x.GraceEndsAt, (DateTime?)null)
                .SetProperty(x => x.SuspendedAt, (DateTime?)null)
                .SetProperty(x => x.DeletionDueAt, (DateTime?)null)
                .SetProperty(x => x.BillingSubscriptionId, (string?)null));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static WebApiHost<Program> StartHost(
        FakeBillingProvider fake, RecordingNoticeSender sender, TimeProvider clock, bool billingOn = true,
        int? graceDays = null, RecordingLogger<RunCustomerBillingCommandHandler>? logs = null,
        int? deletionDays = null, Action<IServiceCollection>? configure = null)
    {
        var options = new WebApiHostOptions
        {
            EnvironmentName = "local",
            TimeProvider = clock,
            ConfigureServices = services =>
            {
                services.AddSingleton<IBillingProvider>(fake);
                services.AddSingleton<ICustomerNoticeSender>(sender);

                if (logs is not null)
                {
                    services.AddSingleton<ILogger<RunCustomerBillingCommandHandler>>(logs);
                }

                configure?.Invoke(services);
            }
        };

        if (graceDays is not null)
        {
            options.Configuration[BillingOptions.GraceDaysVariable] = graceDays.Value.ToString();
        }

        if (deletionDays is not null)
        {
            options.Configuration[BillingOptions.DeletionDaysVariable] = deletionDays.Value.ToString();
        }

        return WebApiHost<Program>.Start(billingOn ? options.Enable() : options);
    }

    private static Task<DataOutput<RunCustomerBillingCommandOutput?>> RunAsync(WebApiHost<Program> host) =>
        host.Services.GetRequiredService<CommandMediator>()
            .ExecuteCommandAsync<RunCustomerBillingCommand, RunCustomerBillingCommandOutput>(
                new RunCustomerBillingCommand());

    private static string NewId(string prefix) => $"{prefix}_{Guid.NewGuid():N}";

    /// <summary>A customer account held by a new Scope Admin (or by no one), with a billed scope unless told not.</summary>
    private async Task<CustomerAccount> AccountAsync(
        Action<CustomerAccount> configure, bool billedScope = true, bool holderless = false,
        bool holderDeleted = false, bool scopeDeleted = false)
    {
        var holder = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { IsDeleted = holderDeleted });
        var account = await CustomerSeeds.AccountAsync(db, Plan.StarterId, CustomerAccountStatuses.Active, holder);

        if (billedScope)
        {
            var scope = await Seeds.ScopeAsync(db, new ScopeOptions { IsDeleted = scopeDeleted });
            await using var scopeContext = db.CreateContext();
            scopeContext.Attach(scope);
            scope.CustomerAccountId = account.Id;
            await scopeContext.SaveChangesAsync();
        }

        await using var context = db.CreateContext();
        context.Attach(account);
        configure(account);

        if (holderless)
        {
            account.PersonId = null;
        }

        await context.SaveChangesAsync();

        return account;
    }

    /// <summary>A <c>PastDue</c> account whose grace ended an hour ago, with a subscription at the fake provider.</summary>
    private Task<CustomerAccount> GraceEndedAsync(
        string? subscription, bool billedScope = true, bool holderless = false, string provider = "fake",
        bool scopeDeleted = false) =>
        AccountAsync(account =>
        {
            account.Status = CustomerAccountStatuses.PastDue;
            account.GraceEndsAt = s_now.AddHours(-1);
            account.LapseCause = LapseCauses.PaymentFailed;
            account.BillingSubscriptionId = subscription;
            account.BillingCustomerId = subscription is null ? null : "ctm_pass";
            account.BillingProvider = subscription is null ? null : provider;
            account.BillingCycle = subscription is null ? null : BillingCycles.Monthly;
        }, billedScope, holderless, scopeDeleted: scopeDeleted);

    /// <summary>A <c>PastDue</c> account whose grace ends at <paramref name="graceEndsAt" />.</summary>
    private Task<CustomerAccount> InGraceAsync(DateTime graceEndsAt, LapseCauses cause = LapseCauses.PaymentFailed) =>
        AccountAsync(account =>
        {
            account.Status = CustomerAccountStatuses.PastDue;
            account.GraceEndsAt = graceEndsAt;
            account.LapseCause = cause;
        });

    private async Task<CustomerAccount> ReadAccountAsync(long id)
    {
        await using var context = db.CreateContext();

        return await context.CustomerAccounts.AsNoTracking().SingleAsync(x => x.Id == id);
    }

    private async Task<List<CustomerNoticeKinds>> NoticesAsync(long accountId)
    {
        await using var context = db.CreateContext();

        return await context.CustomerNotices.AsNoTracking()
            .Where(x => x.CustomerAccountId == accountId)
            .OrderBy(x => x.Id)
            .Select(x => x.Kind)
            .ToListAsync();
    }

    private async Task<List<string>> StatusChangesAsync(Guid accountId)
    {
        await using var context = db.CreateContext();

        return await context.AuditLogs.AsNoTracking()
            .Where(x => x.TargetId == accountId && x.Action.StartsWith(CustomerAccountAuditActions.StatusChangedPrefix))
            .OrderBy(x => x.Id)
            .Select(x => x.Action)
            .ToListAsync();
    }

    private async Task<string> HolderEmailAsync(CustomerAccount account) =>
        (await CustomerSeeds.HolderAsync(db, account)).Email;

    private static async Task<HttpStatusCode> PostActiveEventAsync(
        WebApiHost<Program> host, FakeBillingProvider fake, CustomerAccount account, string subscription)
    {
        fake.WebhookResult = new WebhookReading.Event(new BillingProviderEvent(
            NewId("evt"), "subscription.updated", s_now,
            TestBilling.Subscription(subscription, "ctm_pass", SubscriptionStates.Active, "starter",
                BillingCycles.Monthly, s_now.AddMonths(1), account.PublicId)));

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/billing/fake/webhook")
        {
            Content = new StringContent("""{"any":"body"}""", Encoding.UTF8, "application/json")
        };

        return (await host.Client.SendAsync(request)).StatusCode;
    }

    [FunctionalFact]
    public async Task GivenAGrantThatEndedLongAgo_WhenThePassRuns_ThenPastDueWithAWholeGraceFromNow()
    {
        // Given — a free grant that lapsed more than a year ago, under 2a, which had no grace
        var account = await AccountAsync(x =>
        {
            x.IsComplimentary = true;
            x.ComplimentaryUntil = s_now.AddDays(-400);
        });
        var sender = new RecordingNoticeSender();
        using var host = StartHost(new FakeBillingProvider(), sender, new FakeTimeProvider(s_now));

        // When
        var result = await RunAsync(host);

        // Then — a whole grace from now, on the plan it had, and the day-0 email worded for a free plan
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.True(result.Data!.GrantsEnded >= 1);
        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(CustomerAccountStatuses.PastDue, stored.Status);
        Assert.Equal(s_now + s_grace, stored.GraceEndsAt);
        Assert.Equal(LapseCauses.GrantEnded, stored.LapseCause);
        Assert.Equal(Plan.StarterId, stored.PlanId);
        Assert.False(stored.IsComplimentary);
        Assert.Null(stored.ComplimentaryUntil);
        var sent = Assert.Single(sender.To(await HolderEmailAsync(account)));
        Assert.Equal(CustomerNoticeKinds.GraceStarted, sent.Kind);
        Assert.Equal(LapseCauses.GrantEnded, sent.Cause);
        Assert.Equal(s_now + s_grace, sent.Date);
    }

    [FunctionalFact]
    public async Task GivenPastDueWithGraceEnded_WhenThePassRuns_ThenTheSubscriptionIsCanceledAndTheAccountSuspended()
    {
        // Given
        var subscription = NewId("sub");
        var account = await GraceEndedAsync(subscription);
        var fake = new FakeBillingProvider();
        var sender = new RecordingNoticeSender();
        using var host = StartHost(fake, sender, new FakeTimeProvider(s_now));

        // When
        var result = await RunAsync(host);

        // Then — canceled at the provider, then suspended, forgetting the subscription, and told so
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.True(result.Data!.Suspended >= 1);
        Assert.Contains(subscription, fake.CanceledSubscriptions);
        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(CustomerAccountStatuses.Suspended, stored.Status);
        Assert.Equal(s_now, stored.SuspendedAt);
        Assert.Null(stored.GraceEndsAt);
        Assert.Null(stored.BillingSubscriptionId);
        Assert.Null(stored.BillingCycle);
        Assert.Equal("ctm_pass", stored.BillingCustomerId);
        Assert.Equal(LapseCauses.PaymentFailed, stored.LapseCause);
        Assert.Equal(Plan.StarterId, stored.PlanId);
        var sent = Assert.Single(sender.To(await HolderEmailAsync(account)));
        Assert.Equal(CustomerNoticeKinds.Suspended, sent.Kind);
        Assert.Equal(stored.DeletionDueAt, sent.Date);
        Assert.Equal([CustomerNoticeKinds.Suspended], await NoticesAsync(account.Id));
    }

    [FunctionalFact]
    public async Task GivenSuspended_WhenRead_ThenDeletionIsDueNinetyDaysLater()
    {
        var account = await GraceEndedAsync(NewId("sub"));
        using var host = StartHost(new FakeBillingProvider(), new RecordingNoticeSender(), new FakeTimeProvider(s_now));

        await RunAsync(host);

        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(CustomerAccountStatuses.Suspended, stored.Status);
        Assert.Equal(s_now, stored.SuspendedAt);
        Assert.Equal(s_now.AddDays(90), stored.DeletionDueAt);
    }

    [FunctionalFact]
    public async Task GivenTheProviderUnavailable_WhenGraceEnds_ThenStillPastDueAndTheRunFails()
    {
        // Given
        var subscription = NewId("sub");
        var account = await GraceEndedAsync(subscription);
        var fake = new FakeBillingProvider { CancelSubscriptionResult = BillingResult<bool>.Unavailable() };
        var sender = new RecordingNoticeSender();
        using var host = StartHost(fake, sender, new FakeTimeProvider(s_now));

        // When
        var result = await RunAsync(host);

        // Then — never suspended without a successful cancel; the run reports it, with its counts
        Assert.False(result.Success);
        Assert.NotNull(result.Data);
        Assert.True(result.Data!.CancelFailures >= 1);
        Assert.Contains(subscription, fake.CanceledSubscriptions);
        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(CustomerAccountStatuses.PastDue, stored.Status);
        Assert.Equal(subscription, stored.BillingSubscriptionId);
        Assert.Equal(s_now.AddHours(-1), stored.GraceEndsAt);
        Assert.Null(stored.SuspendedAt);
        Assert.Empty(sender.To(await HolderEmailAsync(account)));
        Assert.Empty(await StatusChangesAsync(account.PublicId));
    }

    [FunctionalFact]
    public async Task GivenBillingOff_WhenThePassRuns_ThenNothingChangesAndNoEmail()
    {
        // Given — billing off (ruling J): the customer can't pay, so the pass holds every account. A lapsed grant, a
        // grace that ended with a subscription held, one in its grace, a suspension whose deletion is due, and a full
        // plan.
        var grant = await AccountAsync(x =>
        {
            x.IsComplimentary = true;
            x.ComplimentaryUntil = s_now.AddDays(-1);
        });
        var subscription = NewId("sub");
        var graceEnded = await GraceEndedAsync(subscription);
        var inGrace = await InGraceAsync(s_now.AddDays(1));
        var deletionDue = await DeletionDueAsync();
        var billedScope = await CustomerSeeds.BilledScopeAsync(db, deletionDue);
        var fullPlan = await FullPlanAsync(x => x.IsComplimentary = true);
        CustomerAccount[] seeded = [grant, graceEnded, inGrace, deletionDue, fullPlan];
        var before = new List<CustomerAccount>();

        foreach (var account in seeded)
        {
            before.Add(await ReadAccountAsync(account.Id));
        }

        var fake = new FakeBillingProvider();
        var sender = new RecordingNoticeSender();
        using var host = StartHost(fake, sender, new FakeTimeProvider(s_now), billingOn: false);

        // When
        var result = await RunAsync(host);

        // Then — a successful run that did nothing: every count 0, no provider call, no notice recorded or sent
        Assert.True(result.Success, string.Join("; ", result.Errors));
        var data = result.Data!;
        int[] counts =
        [
            data.GrantsEnded, data.Suspended, data.ReturnedToNoPlan, data.ScopesDeleted, data.DeletionsCompleted,
            data.NoticesSent, data.NoticeFailures, data.CancelFailures, data.CanceledButRestored, data.AccountsFailed
        ];
        Assert.All(counts, count => Assert.Equal(0, count));
        Assert.Empty(fake.CanceledSubscriptions);

        for (var i = 0; i < seeded.Length; i++)
        {
            var stored = await ReadAccountAsync(seeded[i].Id);
            Assert.Equal(before[i].Status, stored.Status);
            Assert.Equal(before[i].IsComplimentary, stored.IsComplimentary);
            Assert.Equal(before[i].ComplimentaryUntil, stored.ComplimentaryUntil);
            Assert.Equal(before[i].GraceEndsAt, stored.GraceEndsAt);
            Assert.Equal(before[i].SuspendedAt, stored.SuspendedAt);
            Assert.Equal(before[i].DeletionDueAt, stored.DeletionDueAt);
            Assert.Equal(before[i].BillingSubscriptionId, stored.BillingSubscriptionId);
            Assert.Empty(await NoticesAsync(seeded[i].Id));
            Assert.Empty(sender.To(await HolderEmailAsync(seeded[i])));
            Assert.Empty(await StatusChangesAsync(seeded[i].PublicId));
        }

        Assert.True(await ScopeExistsAsync(billedScope));
    }

    [FunctionalFact]
    public async Task GivenASubscriptionAtAnotherProvider_WhenGraceEnds_ThenSuspendedWithoutACancel()
    {
        // Given — a subscription a provider no longer configured gave: the operator cancels it there (FR-BI-18)
        var subscription = NewId("sub");
        var account = await GraceEndedAsync(subscription, provider: "retired");
        var fake = new FakeBillingProvider();
        var logs = new RecordingLogger<RunCustomerBillingCommandHandler>();
        using var host = StartHost(fake, new RecordingNoticeSender(), new FakeTimeProvider(s_now), logs: logs);

        // When
        var result = await RunAsync(host);

        // Then — suspended, which forgets the subscription; the Warning keeps what the operator must cancel, and where
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.DoesNotContain(subscription, fake.CanceledSubscriptions);
        Assert.Equal(CustomerAccountStatuses.Suspended, (await ReadAccountAsync(account.Id)).Status);
        var warning = Assert.Single(logs.Entries,
            x => x.Level == LogLevel.Warning && x.Message.Contains(account.PublicId.ToString()));
        Assert.Contains(subscription, warning.Message);
        Assert.Contains("retired", warning.Message);
    }

    [FunctionalFact]
    public async Task GivenNoBilledScope_WhenGraceEnds_ThenNoPlanAndNoEmail()
    {
        // Given — billed for no scope at all, with a subscription still held (ruling C)
        var subscription = NewId("sub");
        var account = await GraceEndedAsync(subscription, billedScope: false);
        var fake = new FakeBillingProvider();
        var sender = new RecordingNoticeSender();
        using var host = StartHost(fake, sender, new FakeTimeProvider(s_now));

        // When
        var result = await RunAsync(host);

        // Then — canceled first all the same, then back to NoPlan with the lapse and subscription cleared, untold
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.True(result.Data!.ReturnedToNoPlan >= 1);
        Assert.Contains(subscription, fake.CanceledSubscriptions);
        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(CustomerAccountStatuses.NoPlan, stored.Status);
        Assert.Null(stored.PlanId);
        Assert.Null(stored.BillingSubscriptionId);
        Assert.Null(stored.BillingCycle);
        Assert.Null(stored.GraceEndsAt);
        Assert.Null(stored.SuspendedAt);
        Assert.Null(stored.DeletionDueAt);
        Assert.Null(stored.LapseCause);
        Assert.Equal("ctm_pass", stored.BillingCustomerId);
        Assert.Empty(sender.To(await HolderEmailAsync(account)));
        Assert.Empty(await NoticesAsync(account.Id));
        Assert.Equal(["CustomerAccountStatusChanged:pastDue->noPlan"], await StatusChangesAsync(account.PublicId));
    }

    [FunctionalFact]
    public async Task GivenNoBilledScopeAndAFailedCancel_WhenGraceEnds_ThenStillPastDue()
    {
        // Given — ruling C: the cancel comes first for an unbilled account too
        var subscription = NewId("sub");
        var account = await GraceEndedAsync(subscription, billedScope: false);
        var fake = new FakeBillingProvider { CancelSubscriptionResult = BillingResult<bool>.Rejected("refused") };
        using var host = StartHost(fake, new RecordingNoticeSender(), new FakeTimeProvider(s_now));

        // When
        var result = await RunAsync(host);

        // Then
        Assert.False(result.Success);
        Assert.True(result.Data!.CancelFailures >= 1);
        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(CustomerAccountStatuses.PastDue, stored.Status);
        Assert.Equal(subscription, stored.BillingSubscriptionId);
    }

    [FunctionalFact]
    public async Task GivenOnlyALogicallyDeletedBilledScope_WhenGraceEnds_ThenSuspended()
    {
        // Given — a logically deleted scope is still billed: it is deleted with the others if nobody pays
        var account = await GraceEndedAsync(null, scopeDeleted: true);
        using var host = StartHost(new FakeBillingProvider(), new RecordingNoticeSender(), new FakeTimeProvider(s_now));

        // When
        await RunAsync(host);

        // Then
        Assert.Equal(CustomerAccountStatuses.Suspended, (await ReadAccountAsync(account.Id)).Status);
    }

    [FunctionalFact]
    public async Task GivenTheAccountWasRestoredAfterTheCancel_WhenTheSuspensionIsWritten_ThenItStaysActive()
    {
        // Given — the customer's payment goes through while the pass is canceling the subscription: the provider's
        // active event is applied through the webhook between the cancel and the locked write
        var subscription = NewId("sub");
        var account = await GraceEndedAsync(subscription);
        var fake = new FakeBillingProvider();
        var sender = new RecordingNoticeSender();
        using var host = StartHost(fake, sender, new FakeTimeProvider(s_now));
        HttpStatusCode? webhook = null;
        fake.WhileCancellingSubscription = async () =>
        {
            // Bounded: a pass holding the account's row across the provider call would block the webhook for good.
            webhook = await PostActiveEventAsync(host, fake, account, subscription).WaitAsync(TimeSpan.FromSeconds(30));
        };

        // When
        var result = await RunAsync(host);

        // Then — the pass reads the account again under its lock and leaves the restored account as it is; but the
        // subscription it paid with was canceled at the provider, so the run fails for the operator to act (ruling G)
        Assert.Equal(HttpStatusCode.OK, webhook);
        Assert.False(result.Success);
        Assert.Equal(1, result.Data!.CanceledButRestored);
        Assert.Contains(CustomerBillingMessages.CanceledButRestored, result.Errors);
        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(CustomerAccountStatuses.Active, stored.Status);
        Assert.Null(stored.SuspendedAt);
        Assert.Null(stored.DeletionDueAt);
        Assert.Null(stored.GraceEndsAt);
        Assert.Empty(sender.To(await HolderEmailAsync(account)));
        Assert.Equal(["CustomerAccountStatusChanged:pastDue->active"], await StatusChangesAsync(account.PublicId));
    }

    [FunctionalFact]
    public async Task GivenGraceJustStarted_WhenThePassRuns_ThenTheDayZeroEmailIsSentOnce()
    {
        // Given
        var account = await InGraceAsync(s_now + s_grace);
        var sender = new RecordingNoticeSender();
        using var host = StartHost(new FakeBillingProvider(), sender, new FakeTimeProvider(s_now));

        // When — two runs
        var first = await RunAsync(host);
        var second = await RunAsync(host);

        // Then
        Assert.True(first.Success, string.Join("; ", first.Errors));
        Assert.True(second.Success, string.Join("; ", second.Errors));
        var sent = Assert.Single(sender.To(await HolderEmailAsync(account)));
        Assert.Equal(CustomerNoticeKinds.GraceStarted, sent.Kind);
        Assert.Equal(LapseCauses.PaymentFailed, sent.Cause);
        Assert.Equal(s_now + s_grace, sent.Date);
        Assert.Equal(s_now, sent.SentAt);
        Assert.Equal([CustomerNoticeKinds.GraceStarted], await NoticesAsync(account.Id));
    }

    [FunctionalFact]
    public async Task GivenThePassWasDownUntilTwoDaysLeft_WhenItRuns_ThenOnlyTheTwoDaysLeftEmailIsSent()
    {
        // Given — a grace with a day and a half left that no run has seen
        var account = await InGraceAsync(s_now.AddHours(36));
        var sender = new RecordingNoticeSender();
        using var host = StartHost(new FakeBillingProvider(), sender, new FakeTimeProvider(s_now));

        // When
        await RunAsync(host);

        // Then — one email, the latest due; the earlier ones are never sent
        var sent = Assert.Single(sender.To(await HolderEmailAsync(account)));
        Assert.Equal(CustomerNoticeKinds.GraceTwoDaysLeft, sent.Kind);
        Assert.Equal([CustomerNoticeKinds.GraceTwoDaysLeft], await NoticesAsync(account.Id));
    }

    [FunctionalFact]
    public async Task GivenAGraceOfFiveDays_WhenThePassRuns_ThenNoSevenDaysLeftEmailIsEverSent()
    {
        // Given — a configured grace of five days, just started
        var account = await InGraceAsync(s_now.AddDays(5));
        var sender = new RecordingNoticeSender();
        var clock = new FakeTimeProvider(s_now);
        using var host = StartHost(new FakeBillingProvider(), sender, clock, graceDays: 5);

        // When — a run every day of the grace, and one with a day and a half left
        foreach (var at in new[] { 0.0, 1, 2, 3, 3.5, 4 })
        {
            clock.SetUtcNow(s_now.AddDays(at));
            await RunAsync(host);
        }

        // Then
        Assert.Equal(
            [CustomerNoticeKinds.GraceStarted, CustomerNoticeKinds.GraceTwoDaysLeft],
            sender.To(await HolderEmailAsync(account)).Select(x => x.Kind));
        Assert.DoesNotContain(CustomerNoticeKinds.GraceSevenDaysLeft, await NoticesAsync(account.Id));
    }

    [FunctionalFact]
    public async Task GivenTwoRunsAtOnce_WhenGraceEnds_ThenOneCancelOneSuspensionAndOneEmail()
    {
        // Given — a second instance runs the whole pass while the first is waiting on the provider's cancel: the
        // account is still PastDue with its grace ended to the second, and nothing is locked in the database
        var subscription = NewId("sub");
        var account = await GraceEndedAsync(subscription);
        var fake = new FakeBillingProvider();
        var sender = new RecordingNoticeSender();
        using var host = StartHost(fake, sender, new FakeTimeProvider(s_now));
        Task<DataOutput<RunCustomerBillingCommandOutput?>>? second = null;
        fake.WhileCancellingSubscription = async () =>
        {
            if (second is null && fake.CanceledSubscriptions.Contains(subscription))
            {
                second = RunAsync(host);
                await second.WaitAsync(TimeSpan.FromSeconds(30));
            }
        };

        // When
        var first = await RunAsync(host);

        // Then — one cancel, one suspension, one audit of it, one email
        Assert.NotNull(second);
        Assert.True(first.Success, string.Join("; ", first.Errors));
        Assert.True((await second).Success, string.Join("; ", (await second).Errors));
        Assert.Single(fake.CanceledSubscriptions, x => x == subscription);
        Assert.Equal(CustomerAccountStatuses.Suspended, (await ReadAccountAsync(account.Id)).Status);
        Assert.Equal(["CustomerAccountStatusChanged:pastDue->suspended"], await StatusChangesAsync(account.PublicId));
        Assert.Single(sender.To(await HolderEmailAsync(account)));
        Assert.Equal([CustomerNoticeKinds.Suspended], await NoticesAsync(account.Id));
    }

    [FunctionalFact]
    public async Task GivenAHolderlessAccount_WhenGraceEnds_ThenItMovesWithoutAnEmail()
    {
        // Given — a holderless account, and one whose holder is logically deleted (ruling 10)
        var holderless = await GraceEndedAsync(null, holderless: true);
        var deletedHolder = await AccountAsync(x =>
        {
            x.Status = CustomerAccountStatuses.PastDue;
            x.GraceEndsAt = s_now.AddHours(-1);
            x.LapseCause = LapseCauses.PaymentFailed;
        }, holderDeleted: true);
        var sender = new RecordingNoticeSender();
        using var host = StartHost(new FakeBillingProvider(), sender, new FakeTimeProvider(s_now));

        // When
        var result = await RunAsync(host);

        // Then — both suspended, neither told, nothing recorded
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(CustomerAccountStatuses.Suspended, (await ReadAccountAsync(holderless.Id)).Status);
        Assert.Equal(CustomerAccountStatuses.Suspended, (await ReadAccountAsync(deletedHolder.Id)).Status);
        Assert.Empty(await NoticesAsync(holderless.Id));
        Assert.Empty(await NoticesAsync(deletedHolder.Id));
        Assert.Empty(sender.To(await HolderEmailAsync(deletedHolder)));
    }

    [FunctionalFact]
    public async Task GivenATransition_WhenAudited_ThenAStatusChangedEntryTargetsTheAccount()
    {
        // Given — a grant that ended and a grace that ended
        var grant = await AccountAsync(x =>
        {
            x.IsComplimentary = true;
            x.ComplimentaryUntil = s_now.AddDays(-1);
        });
        var lapsed = await GraceEndedAsync(NewId("sub"));
        using var host = StartHost(new FakeBillingProvider(), new RecordingNoticeSender(), new FakeTimeProvider(s_now));

        // When
        var result = await RunAsync(host);

        // Then — each transition audited as its own entry, on its own account
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(["CustomerAccountStatusChanged:active->pastDue"], await StatusChangesAsync(grant.PublicId));
        Assert.Equal(["CustomerAccountStatusChanged:pastDue->suspended"], await StatusChangesAsync(lapsed.PublicId));
    }

    [FunctionalFact]
    public async Task GivenACancelFailureBesideASuspension_WhenAudited_ThenTheSuspensionIsStillAudited()
    {
        // Given — one account whose cancel fails, and one with nothing to cancel: the run fails, but the suspension
        // it committed stands (ruling 9), so its audit entry must too
        var failing = await GraceEndedAsync(NewId("sub"));
        var suspended = await GraceEndedAsync(null);
        var fake = new FakeBillingProvider { CancelSubscriptionResult = BillingResult<bool>.Unavailable() };
        using var host = StartHost(fake, new RecordingNoticeSender(), new FakeTimeProvider(s_now));

        // When
        var result = await RunAsync(host);

        // Then
        Assert.False(result.Success);
        Assert.Equal(CustomerAccountStatuses.PastDue, (await ReadAccountAsync(failing.Id)).Status);
        Assert.Equal(CustomerAccountStatuses.Suspended, (await ReadAccountAsync(suspended.Id)).Status);
        Assert.Empty(await StatusChangesAsync(failing.PublicId));
        Assert.Equal(["CustomerAccountStatusChanged:pastDue->suspended"], await StatusChangesAsync(suspended.PublicId));
    }

    [FunctionalFact]
    public async Task GivenAFailedSend_WhenThePassRunsAgain_ThenTheNoticeIsCountedAndNotRetried()
    {
        // Given — a mail server that refuses the day-0 email
        var account = await InGraceAsync(s_now + s_grace);
        var sender = new RecordingNoticeSender { Accepts = false };
        using var host = StartHost(new FakeBillingProvider(), sender, new FakeTimeProvider(s_now));

        // When
        var first = await RunAsync(host);
        var second = await RunAsync(host);

        // Then — recorded first, so it is not sent again; a failed send doesn't fail the run
        Assert.True(first.Success, string.Join("; ", first.Errors));
        Assert.True(first.Data!.NoticeFailures >= 1);
        Assert.True(second.Success, string.Join("; ", second.Errors));
        Assert.Single(sender.To(await HolderEmailAsync(account)));
        Assert.Equal([CustomerNoticeKinds.GraceStarted], await NoticesAsync(account.Id));
    }

    // Part 2 (FR-BI-20, FR-BI-23): the deletion of a suspended account's scopes, the suspension stage's reminders
    // and "your plan is full".

    /// <summary>When the deletion-due accounts were suspended: the deletion period ago, and an hour.</summary>
    private static readonly DateTime s_suspendedAt = s_now.AddDays(-90).AddHours(-1);

    /// <summary>A <c>Suspended</c> account whose deletion fell due an hour ago; the test adds its scopes.</summary>
    private Task<CustomerAccount> DeletionDueAsync() =>
        AccountAsync(account =>
        {
            account.Status = CustomerAccountStatuses.Suspended;
            account.SuspendedAt = s_suspendedAt;
            account.DeletionDueAt = s_now.AddHours(-1);
            account.LapseCause = LapseCauses.PaymentFailed;
            account.BillingCustomerId = "ctm_pass";
            account.BillingProvider = "fake";
        }, billedScope: false);

    /// <summary>An <c>Active</c> account on a plan of one user, which one live <c>User</c> already takes.</summary>
    private async Task<CustomerAccount> FullPlanAsync(Action<CustomerAccount> configure)
    {
        var (_, account) = await CustomerSeeds.ScopeAtUserLimitAsync(db);
        await using var context = db.CreateContext();
        context.Attach(account);
        configure(account);
        await context.SaveChangesAsync();

        return account;
    }

    private async Task<GoogleUser> GoogleUserAsync(Scope scope)
    {
        await using var context = db.CreateContext();
        var googleUser = new GoogleUser
        {
            PublicId = Guid.NewGuid(),
            GoogleId = $"google-sub-{Guid.NewGuid():N}",
            Name = "Google Signer",
            Email = $"signer-{Guid.NewGuid():N}@gmail.test",
            EmailVerified = true,
            ScopeId = scope.Id,
            UpdatedAt = s_now
        };
        context.GoogleUsers.Add(googleUser);
        await context.SaveChangesAsync();

        return googleUser;
    }

    private async Task<bool> ScopeExistsAsync(Scope scope)
    {
        await using var context = db.CreateContext();

        return await context.Scopes.AsNoTracking().AnyAsync(x => x.Id == scope.Id);
    }

    private async Task<List<DateTime>> CycleKeysAsync(long accountId, CustomerNoticeKinds kind)
    {
        await using var context = db.CreateContext();

        return await context.CustomerNotices.AsNoTracking()
            .Where(x => x.CustomerAccountId == accountId && x.Kind == kind)
            .OrderBy(x => x.Id)
            .Select(x => x.CycleKey)
            .ToListAsync();
    }

    private Task<(AppDbContext Context, IDbContextTransaction Transaction, int Pid)> HoldAccountLockAsync(
        long accountId) =>
        LockWaits.HoldAccountLockAsync(db, accountId);

    private Task WaitForLockWaitersAsync(int holderPid, int count, params Task[] runs) =>
        LockWaits.WaitForLockWaitersAsync(db, holderPid, count, runs);

    [FunctionalFact]
    public async Task GivenDeletionDue_WhenThePassRuns_ThenEveryBilledScopeIsDeletedAndTheAccountIsNoPlan()
    {
        // Given — a live billed scope with a User, a Google user and an application; a logically deleted one with a
        // logically deleted User; and one a co-owner still owns, with a User
        var account = await DeletionDueAsync();
        var holder = await CustomerSeeds.HolderAsync(db, account);
        var live = await CustomerSeeds.BilledScopeAsync(db, account);
        var deleted = await CustomerSeeds.BilledScopeAsync(db, account, new ScopeOptions { IsDeleted = true });
        var coOwned = await CustomerSeeds.BilledScopeAsync(db, account);
        var coOwner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [coOwned] });
        Person[] users =
        [
            await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = live }),
            await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = deleted, IsDeleted = true }),
            await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = coOwned })
        ];
        var googleUser = await GoogleUserAsync(live);
        var application = await ApplicationSeeds.SeedApplicationAsync(db, live, holder);
        using var host = StartHost(new FakeBillingProvider(), new RecordingNoticeSender(), new FakeTimeProvider(s_now));

        // When
        var result = await RunAsync(host);

        // Then — every billed scope is gone, with everyone and everything in it, the people tombstoned
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.True(result.Data!.DeletionsCompleted >= 1);
        Assert.True(result.Data.ScopesDeleted >= 3);
        Assert.False(await ScopeExistsAsync(live));
        Assert.False(await ScopeExistsAsync(deleted));
        Assert.False(await ScopeExistsAsync(coOwned));

        await using (var context = db.CreateContext())
        {
            var userIds = users.Select(x => x.Id).ToList();
            Assert.False(await context.Persons.AnyAsync(x => userIds.Contains(x.Id)));
            Assert.False(await context.GoogleUsers.AnyAsync(x => x.Id == googleUser.Id));
            Assert.False(await context.Applications.AnyAsync(x => x.Id == application.Id));
            var tombstones = await context.ErasedSubjects.AsNoTracking().Select(x => x.Id).ToListAsync();
            Assert.All(users.Select(x => x.PublicId).Append(googleUser.PublicId), id => Assert.Contains(id, tombstones));
            Assert.True(await context.Persons.AnyAsync(x => x.Id == coOwner.Id && !x.IsDeleted));
        }

        // and the account is back to NoPlan, its lapse cleared and the provider's customer kept
        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(CustomerAccountStatuses.NoPlan, stored.Status);
        Assert.Null(stored.PlanId);
        Assert.Null(stored.BillingCycle);
        Assert.Null(stored.CurrentPeriodEndsAt);
        Assert.Null(stored.SuspendedAt);
        Assert.Null(stored.DeletionDueAt);
        Assert.Null(stored.LapseCause);
        Assert.Equal("ctm_pass", stored.BillingCustomerId);
        Assert.Equal(["CustomerAccountStatusChanged:suspended->noPlan"], await StatusChangesAsync(account.PublicId));
    }

    [FunctionalFact]
    public async Task GivenDeletionDue_WhenThePassRuns_ThenThePurgedScopesAreLoggedByPublicId()
    {
        // Given — two billed scopes, named, and a holder with an email
        var account = await DeletionDueAsync();
        var holder = await CustomerSeeds.HolderAsync(db, account);
        var first = await CustomerSeeds.BilledScopeAsync(db, account, new ScopeOptions { Name = $"named-{Guid.NewGuid():N}" });
        var second = await CustomerSeeds.BilledScopeAsync(db, account, new ScopeOptions { IsDeleted = true });
        var logs = new RecordingLogger<RunCustomerBillingCommandHandler>();
        using var host = StartHost(
            new FakeBillingProvider(), new RecordingNoticeSender(), new FakeTimeProvider(s_now), logs: logs);

        // When
        var result = await RunAsync(host);

        // Then — one Information line names the account and its purged scopes by public id, and no name or email
        Assert.True(result.Success, string.Join("; ", result.Errors));
        var line = Assert.Single(logs.Entries,
            x => x.Level == LogLevel.Information && x.Message.Contains(account.PublicId.ToString()));
        Assert.Contains(first.PublicId.ToString(), line.Message);
        Assert.Contains(second.PublicId.ToString(), line.Message);
        Assert.DoesNotContain(first.Name, line.Message);
        Assert.DoesNotContain(holder.Email, line.Message);
    }

    [FunctionalFact]
    public async Task GivenDeletionDue_WhenThePassRuns_ThenTheHolderAndTheAccountRemainAndTheEmailIsSent()
    {
        // Given
        var account = await DeletionDueAsync();
        await CustomerSeeds.BilledScopeAsync(db, account);
        var sender = new RecordingNoticeSender();
        using var host = StartHost(new FakeBillingProvider(), sender, new FakeTimeProvider(s_now));

        // When — two runs
        var first = await RunAsync(host);
        var second = await RunAsync(host);

        // Then — the holder and the account remain, and the holder is told once, dated by the suspension
        Assert.True(first.Success, string.Join("; ", first.Errors));
        Assert.True(second.Success, string.Join("; ", second.Errors));
        var holder = await CustomerSeeds.HolderAsync(db, account);
        Assert.False(holder.IsDeleted);
        Assert.Equal(holder.Id, (await ReadAccountAsync(account.Id)).PersonId);
        var sent = Assert.Single(sender.To(holder.Email));
        Assert.Equal(CustomerNoticeKinds.ScopesDeleted, sent.Kind);
        Assert.Equal(s_suspendedAt, sent.Date);
        Assert.Equal([CustomerNoticeKinds.ScopesDeleted], await NoticesAsync(account.Id));
        Assert.Equal([s_suspendedAt], await CycleKeysAsync(account.Id, CustomerNoticeKinds.ScopesDeleted));
    }

    [FunctionalFact]
    public async Task GivenDeletionDue_WhenTheAccountWasRestoredFirst_ThenNothingIsDeleted()
    {
        // Given — the customer pays while the pass deletes: the payment holds the account's row, and the pass, its
        // scopes already purged in its transaction, waits for it
        var account = await DeletionDueAsync();
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        var user = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        var sender = new RecordingNoticeSender();
        using var host = StartHost(new FakeBillingProvider(), sender, new FakeTimeProvider(s_now));
        var (payment, transaction, holderPid) = await HoldAccountLockAsync(account.Id);
        Task<DataOutput<RunCustomerBillingCommandOutput?>> run;

        await using (payment)
        await using (transaction)
        {
            run = RunAsync(host);
            await WaitForLockWaitersAsync(holderPid, 1, run);

            // When — the payment restores the account and commits
            await payment.CustomerAccounts.Where(x => x.Id == account.Id).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.Status, CustomerAccountStatuses.Active)
                .SetProperty(x => x.SuspendedAt, (DateTime?)null)
                .SetProperty(x => x.DeletionDueAt, (DateTime?)null)
                .SetProperty(x => x.LapseCause, (LapseCauses?)null));
            await transaction.CommitAsync();
        }

        var result = await run.WaitAsync(TimeSpan.FromSeconds(30));

        // Then — the pass reads the account restored under its lock and rolls its purge back: nothing is deleted
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.True(await ScopeExistsAsync(scope));
        await using (var context = db.CreateContext())
        {
            Assert.True(await context.Persons.AnyAsync(x => x.Id == user.Id));
            Assert.False(await context.ErasedSubjects.AnyAsync(x => x.Id == user.PublicId));
        }

        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(CustomerAccountStatuses.Active, stored.Status);
        Assert.Equal(Plan.StarterId, stored.PlanId);
        Assert.Empty(sender.To(await HolderEmailAsync(account)));
        Assert.Empty(await NoticesAsync(account.Id));
        Assert.Empty(await StatusChangesAsync(account.PublicId));
    }

    [FunctionalFact]
    public async Task GivenAnUnbilledScopeAndAnotherAccountsScope_WhenTheDeletionRuns_ThenBothRemain()
    {
        // Given — the holder also owns an unbilled scope, and another account, in force, has its own scope
        var account = await DeletionDueAsync();
        var billed = await CustomerSeeds.BilledScopeAsync(db, account);
        var holder = await CustomerSeeds.HolderAsync(db, account);
        var unbilled = await Seeds.ScopeAsync(db);
        await using (var context = db.CreateContext())
        {
            context.ScopeOwners.Add(new ScopeOwner { ScopeId = unbilled.Id, PersonId = holder.Id });
            await context.SaveChangesAsync();
        }

        var other = await AccountAsync(_ => { });
        var othersScope = await CustomerSeeds.BilledScopeAsync(db, other);
        using var host = StartHost(new FakeBillingProvider(), new RecordingNoticeSender(), new FakeTimeProvider(s_now));

        // When
        var result = await RunAsync(host);

        // Then
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.False(await ScopeExistsAsync(billed));
        Assert.True(await ScopeExistsAsync(unbilled));
        Assert.True(await ScopeExistsAsync(othersScope));
        Assert.Equal(CustomerAccountStatuses.Active, (await ReadAccountAsync(other.Id)).Status);
    }

    [FunctionalFact]
    public async Task GivenTwoRunsAtOnce_WhenDeletionIsDue_ThenTheScopesAreDeletedOnceAndOneEmail()
    {
        // Given — two instances both read the account as due before either deletes: the account's row is held, so
        // the first to lock its scopes waits on the row and the other waits on the scopes
        var account = await DeletionDueAsync();
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        var sender = new RecordingNoticeSender();
        var logs = new RecordingLogger<RunCustomerBillingCommandHandler>();
        using var host = StartHost(new FakeBillingProvider(), sender, new FakeTimeProvider(s_now), logs: logs);
        var (holding, transaction, holderPid) = await HoldAccountLockAsync(account.Id);
        Task<DataOutput<RunCustomerBillingCommandOutput?>> first;
        Task<DataOutput<RunCustomerBillingCommandOutput?>> second;

        await using (holding)
        await using (transaction)
        {
            first = RunAsync(host);
            second = RunAsync(host);
            await WaitForLockWaitersAsync(holderPid, 2, first, second);

            // When — the row is let go
            await transaction.RollbackAsync();
        }

        var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30));

        // Then — one deletion, one transition, one email
        Assert.All(results, result => Assert.True(result.Success, string.Join("; ", result.Errors)));
        Assert.Equal(1, results.Sum(result => result.Data!.DeletionsCompleted));
        Assert.False(await ScopeExistsAsync(scope));
        Assert.Equal(CustomerAccountStatuses.NoPlan, (await ReadAccountAsync(account.Id)).Status);
        Assert.Equal(["CustomerAccountStatusChanged:suspended->noPlan"], await StatusChangesAsync(account.PublicId));
        Assert.Single(sender.To(await HolderEmailAsync(account)));
        Assert.Equal([CustomerNoticeKinds.ScopesDeleted], await NoticesAsync(account.Id));

        // and the run that came second says the account was handled by the other, not that it was restored
        var accountId = account.PublicId.ToString();
        Assert.DoesNotContain(logs.Entries, x => x.Level >= LogLevel.Warning && x.Message.Contains(accountId));
        Assert.Single(logs.Entries, x => x.Level == LogLevel.Information && x.Message.Contains(accountId)
                                         && x.Message.Contains("already handled elsewhere"));
    }

    [FunctionalFact]
    public async Task GivenDeletionDue_WhenAGrantWaitsBehindTheDeletion_ThenTheGrantIsAppliedOnWhatTheDeletionLeft()
    {
        // Given — a suspended account whose deletion is due, its last paid period's end still recorded; its row is
        // held, so the pass, its scopes purged in its transaction, waits on it first and a System Admin's grant after
        var account = await AccountAsync(x =>
        {
            x.Status = CustomerAccountStatuses.Suspended;
            x.SuspendedAt = s_suspendedAt;
            x.DeletionDueAt = s_now.AddHours(-1);
            x.LapseCause = LapseCauses.PaymentFailed;
            x.BillingCustomerId = "ctm_pass";
            x.BillingProvider = "fake";
            x.CurrentPeriodEndsAt = s_suspendedAt.AddDays(-14);
        }, billedScope: false);
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        using var host = StartHost(new FakeBillingProvider(), new RecordingNoticeSender(), new FakeTimeProvider(s_now));
        var (holding, transaction, holderPid) = await HoldAccountLockAsync(account.Id);
        Task<DataOutput<RunCustomerBillingCommandOutput?>> run;
        Task<DataOutput<CustomerAccountCommandOutput?>> grant;

        await using (holding)
        await using (transaction)
        {
            run = RunAsync(host);
            await WaitForLockWaitersAsync(holderPid, 1, run);
            grant = host.Services.GetRequiredService<CommandMediator>()
                .ExecuteCommandAsync<GrantComplimentaryPlanCommand, CustomerAccountCommandOutput>(
                    new GrantComplimentaryPlanCommand { AccountId = account.PublicId, Plan = "scale" });
            await WaitForLockWaitersAsync(holderPid, 2, run, grant);

            // When — the row is let go: the deletion goes first, then the grant
            await transaction.RollbackAsync();
        }

        var result = await run.WaitAsync(TimeSpan.FromSeconds(30));
        var granted = await grant.WaitAsync(TimeSpan.FromSeconds(30));

        // Then — the scopes are deleted, and the grant, read under the lock after the deletion, makes the account
        // Active with no scope: its answer is the row, and nothing the deletion cleared is written back
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.True(granted.Success, string.Join("; ", granted.Errors));
        Assert.False(await ScopeExistsAsync(scope));
        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(CustomerAccountStatuses.Active, stored.Status);
        Assert.Equal(Plan.ScaleId, stored.PlanId);
        Assert.True(stored.IsComplimentary);
        Assert.Null(stored.SuspendedAt);
        Assert.Null(stored.DeletionDueAt);
        Assert.Null(stored.LapseCause);
        Assert.Null(stored.CurrentPeriodEndsAt);
        Assert.Equal("ctm_pass", stored.BillingCustomerId);
        Assert.Equal("active", granted.Data!.Status);
        Assert.Equal(0, granted.Data.Scopes);
        Assert.Equal(["CustomerAccountStatusChanged:suspended->noPlan"], await StatusChangesAsync(account.PublicId));
    }

    [FunctionalFact]
    public async Task GivenAHolderlessAccountDeletionDue_WhenThePassRuns_ThenTheAccountIsDeletedToo()
    {
        // Given — its holder was deleted while a co-owner kept the scope (FR-BI-07)
        var account = await DeletionDueAsync();
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        await using (var context = db.CreateContext())
        {
            await context.CustomerAccounts.Where(x => x.Id == account.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.PersonId, (long?)null));
        }

        using var host = StartHost(new FakeBillingProvider(), new RecordingNoticeSender(), new FakeTimeProvider(s_now));

        // When
        var result = await RunAsync(host);

        // Then — as UC-05 does for a holderless account's last scope, the account goes with it, untold
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.False(await ScopeExistsAsync(scope));
        await using (var context = db.CreateContext())
        {
            Assert.False(await context.CustomerAccounts.AnyAsync(x => x.Id == account.Id));
        }
    }

    [FunctionalFact]
    public async Task GivenSuspendedForSixtyDays_WhenThePassRuns_ThenTheThirtyDaysLeftEmailIsSent()
    {
        // Given — suspended sixty days ago, its Suspended notice never sent (the pass was down)
        var account = await AccountAsync(x =>
        {
            x.Status = CustomerAccountStatuses.Suspended;
            x.SuspendedAt = s_now.AddDays(-60);
            x.DeletionDueAt = s_now.AddDays(30);
            x.LapseCause = LapseCauses.PaymentFailed;
        });
        var sender = new RecordingNoticeSender();
        using var host = StartHost(new FakeBillingProvider(), sender, new FakeTimeProvider(s_now));

        // When — two runs
        var first = await RunAsync(host);
        var second = await RunAsync(host);

        // Then — only the latest due, once, keyed by the suspension
        Assert.True(first.Success, string.Join("; ", first.Errors));
        Assert.True(second.Success, string.Join("; ", second.Errors));
        var sent = Assert.Single(sender.To(await HolderEmailAsync(account)));
        Assert.Equal(CustomerNoticeKinds.DeletionThirtyDaysLeft, sent.Kind);
        Assert.Equal(s_now.AddDays(30), sent.Date);
        Assert.Equal([CustomerNoticeKinds.DeletionThirtyDaysLeft], await NoticesAsync(account.Id));
        Assert.Equal([s_now.AddDays(-60)], await CycleKeysAsync(account.Id, CustomerNoticeKinds.DeletionThirtyDaysLeft));
        Assert.Equal(CustomerAccountStatuses.Suspended, (await ReadAccountAsync(account.Id)).Status);
    }

    [FunctionalFact]
    public async Task GivenAFullPlan_WhenThePassRunsTwiceInAPeriod_ThenOnePlanFullEmail()
    {
        // Given
        var account = await FullPlanAsync(x =>
        {
            x.BillingCycle = BillingCycles.Monthly;
            x.CurrentPeriodEndsAt = s_now.AddDays(20);
        });
        var sender = new RecordingNoticeSender();
        var clock = new FakeTimeProvider(s_now);
        using var host = StartHost(new FakeBillingProvider(), sender, clock);

        // When — a run now, and one a day later
        var first = await RunAsync(host);
        clock.SetUtcNow(s_now.AddDays(1));
        var second = await RunAsync(host);

        // Then
        Assert.True(first.Success, string.Join("; ", first.Errors));
        Assert.True(second.Success, string.Join("; ", second.Errors));
        var sent = Assert.Single(sender.To(await HolderEmailAsync(account)));
        Assert.Equal(CustomerNoticeKinds.PlanFull, sent.Kind);
        Assert.Equal(1, sent.Users);
        Assert.Equal(1, sent.MaxUsers);
        Assert.Equal([s_now.AddDays(20)], await CycleKeysAsync(account.Id, CustomerNoticeKinds.PlanFull));
    }

    [FunctionalFact]
    public async Task GivenAFullPlan_WhenTheNextPeriodStarts_ThenAnotherPlanFullEmail()
    {
        // Given — told once in this period
        var account = await FullPlanAsync(x =>
        {
            x.BillingCycle = BillingCycles.Monthly;
            x.CurrentPeriodEndsAt = s_now.AddDays(20);
        });
        var sender = new RecordingNoticeSender();
        var clock = new FakeTimeProvider(s_now);
        using var host = StartHost(new FakeBillingProvider(), sender, clock);
        await RunAsync(host);

        // When — the subscription renews, and the pass runs in the new period
        await using (var context = db.CreateContext())
        {
            await context.CustomerAccounts.Where(x => x.Id == account.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.CurrentPeriodEndsAt, s_now.AddDays(51)));
        }

        clock.SetUtcNow(s_now.AddDays(21));
        var result = await RunAsync(host);

        // Then
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(
            [CustomerNoticeKinds.PlanFull, CustomerNoticeKinds.PlanFull],
            sender.To(await HolderEmailAsync(account)).Select(x => x.Kind));
        Assert.Equal(
            [s_now.AddDays(20), s_now.AddDays(51)], await CycleKeysAsync(account.Id, CustomerNoticeKinds.PlanFull));
    }

    [FunctionalFact]
    public async Task GivenAFreeAccountWithAFullPlan_WhenTheMonthTurns_ThenAnotherPlanFullEmail()
    {
        // Given — a free grant with no end and no billing period
        var account = await FullPlanAsync(x => x.IsComplimentary = true);
        var sender = new RecordingNoticeSender();
        var clock = new FakeTimeProvider(s_now);
        using var host = StartHost(new FakeBillingProvider(), sender, clock);

        // When — runs on 1 March, at the end of March, and as April starts
        foreach (var at in new[]
                 {
                     s_now, new DateTime(2001, 3, 31, 23, 0, 0, DateTimeKind.Utc),
                     new DateTime(2001, 4, 1, 0, 0, 0, DateTimeKind.Utc)
                 })
        {
            clock.SetUtcNow(at);
            var result = await RunAsync(host);
            Assert.True(result.Success, string.Join("; ", result.Errors));
        }

        // Then — one email a month, keyed by the month's first instant
        Assert.Equal(
            [CustomerNoticeKinds.PlanFull, CustomerNoticeKinds.PlanFull],
            sender.To(await HolderEmailAsync(account)).Select(x => x.Kind));
        Assert.Equal(
            [new DateTime(2001, 3, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2001, 4, 1, 0, 0, 0, DateTimeKind.Utc)],
            await CycleKeysAsync(account.Id, CustomerNoticeKinds.PlanFull));
    }

    [FunctionalFact]
    public async Task GivenAFreeGrantWithAnOldPeriodEnd_WhenTheMonthTurns_ThenAnotherPlanFullEmail()
    {
        // Given — an account that once paid, then restored by a free grant: the grant keeps the old period's end
        var oldPeriodEnd = new DateTime(2001, 1, 15, 0, 0, 0, DateTimeKind.Utc);
        var account = await FullPlanAsync(x =>
        {
            x.IsComplimentary = true;
            x.CurrentPeriodEndsAt = oldPeriodEnd;
        });
        var sender = new RecordingNoticeSender();
        var clock = new FakeTimeProvider(s_now);
        using var host = StartHost(new FakeBillingProvider(), sender, clock);

        // When — a run in March, and one in April
        foreach (var at in new[] { s_now, new DateTime(2001, 4, 2, 12, 0, 0, DateTimeKind.Utc) })
        {
            clock.SetUtcNow(at);
            var result = await RunAsync(host);
            Assert.True(result.Success, string.Join("; ", result.Errors));
        }

        // Then — once a month, keyed by the month, never by the stale period end
        Assert.Equal(
            [CustomerNoticeKinds.PlanFull, CustomerNoticeKinds.PlanFull],
            sender.To(await HolderEmailAsync(account)).Select(x => x.Kind));
        Assert.Equal(
            [new DateTime(2001, 3, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2001, 4, 1, 0, 0, 0, DateTimeKind.Utc)],
            await CycleKeysAsync(account.Id, CustomerNoticeKinds.PlanFull));
    }

    // The deferred review findings: a cancel that already happened, a batch stuck on failing cancels, the live
    // holder, the claim released before another run takes it, and the deletion stage's reminders.

    [FunctionalFact]
    public async Task GivenACancelRefusedForASubscriptionAlreadyCanceled_WhenGraceEnds_ThenSuspended()
    {
        // Given — an earlier run's cancel went through but its write didn't: the provider now refuses the cancel of a
        // canceled subscription, and says, when asked, that it is canceled
        var subscription = NewId("sub");
        var account = await GraceEndedAsync(subscription);
        var fake = new FakeBillingProvider
        {
            CancelSubscriptionResult = BillingResult<bool>.Rejected("subscription_is_canceled_action_invalid"),
            SubscriptionStateResult =
                BillingResult<SubscriptionCancellationStates>.Ok(SubscriptionCancellationStates.Canceled)
        };
        var sender = new RecordingNoticeSender();
        using var host = StartHost(fake, sender, new FakeTimeProvider(s_now));

        // When
        var result = await RunAsync(host);

        // Then — as after a cancel that succeeded: suspended, the subscription forgotten, told so
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(0, result.Data!.CancelFailures);
        Assert.Contains(subscription, fake.SubscriptionStateReads);
        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(CustomerAccountStatuses.Suspended, stored.Status);
        Assert.Null(stored.BillingSubscriptionId);
        Assert.Equal(CustomerNoticeKinds.Suspended, Assert.Single(sender.To(await HolderEmailAsync(account))).Kind);
        Assert.Equal(["CustomerAccountStatusChanged:pastDue->suspended"], await StatusChangesAsync(account.PublicId));
    }

    [FunctionalFact]
    public async Task GivenACancelRefusedForALiveSubscription_WhenGraceEnds_ThenStillPastDue()
    {
        // Given — the provider refuses the cancel, and the subscription is not canceled there
        var subscription = NewId("sub");
        var account = await GraceEndedAsync(subscription);
        var fake = new FakeBillingProvider
        {
            CancelSubscriptionResult = BillingResult<bool>.Rejected("refused"),
            SubscriptionStateResult =
                BillingResult<SubscriptionCancellationStates>.Ok(SubscriptionCancellationStates.NotCanceled)
        };
        using var host = StartHost(fake, new RecordingNoticeSender(), new FakeTimeProvider(s_now));

        // When
        var result = await RunAsync(host);

        // Then — the cancel's failure stands
        Assert.False(result.Success);
        Assert.Equal(1, result.Data!.CancelFailures);
        Assert.Contains(subscription, fake.SubscriptionStateReads);
        var stored = await ReadAccountAsync(account.Id);
        Assert.Equal(CustomerAccountStatuses.PastDue, stored.Status);
        Assert.Equal(subscription, stored.BillingSubscriptionId);
        Assert.Empty(await StatusChangesAsync(account.PublicId));
    }

    /// <summary>
    ///     <paramref name="count" /> accounts billed for no scope whose grace ended two hours ago, each holding a
    ///     subscription at the fake provider, so step 2 calls the provider for each.
    /// </summary>
    private async Task<List<CustomerAccount>> StuckOnTheirCancelAsync(int count)
    {
        var stuck = new List<CustomerAccount>();

        for (var i = 0; i < count; i++)
        {
            stuck.Add(await AccountAsync(x =>
            {
                x.Status = CustomerAccountStatuses.PastDue;
                x.GraceEndsAt = s_now.AddHours(-2);
                x.LapseCause = LapseCauses.PaymentFailed;
                x.BillingSubscriptionId = NewId("sub");
                x.BillingCustomerId = "ctm_pass";
                x.BillingProvider = "fake";
                x.BillingCycle = BillingCycles.Monthly;
            }, billedScope: false));
        }

        return stuck;
    }

    /// <summary>An account whose grace ended half an hour ago, with nothing to cancel: reached, it is suspended.</summary>
    private Task<CustomerAccount> FreshlyDueAsync() => AccountAsync(x =>
    {
        x.Status = CustomerAccountStatuses.PastDue;
        x.GraceEndsAt = s_now.AddMinutes(-30);
        x.LapseCause = LapseCauses.PaymentFailed;
    });

    [FunctionalFact]
    public async Task GivenMoreAccountsStuckOnTheirCancelThanABatch_WhenANewerGraceEnds_ThenItIsStillSuspended()
    {
        // Given — 101 accounts whose cancel the provider keeps refusing (their subscriptions live), all due before a
        // fresh one with nothing to cancel
        var stuck = await StuckOnTheirCancelAsync(RunCustomerBillingCommandHandler.BatchSize + 1);
        var fresh = await FreshlyDueAsync();
        var fake = new FakeBillingProvider { CancelSubscriptionResult = BillingResult<bool>.Rejected("refused") };
        using var host = StartHost(fake, new RecordingNoticeSender(), new FakeTimeProvider(s_now));

        // When
        var result = await RunAsync(host);

        // Then — the stuck accounts don't fill the batch: the fresh one is reached and suspended
        Assert.Equal(CustomerAccountStatuses.Suspended, (await ReadAccountAsync(fresh.Id)).Status);
        Assert.True(result.Data!.CancelFailures >= stuck.Count);
        Assert.Equal(CustomerAccountStatuses.PastDue, (await ReadAccountAsync(stuck[^1].Id)).Status);
    }

    [FunctionalFact]
    public async Task GivenTheProviderUnavailable_WhenMoreGracesEndedThanABatch_ThenTheStepStopsAtTheBatch()
    {
        // Given — 101 accounts due, and a provider that answers no cancel (down, each call after its timeout)
        await StuckOnTheirCancelAsync(RunCustomerBillingCommandHandler.BatchSize + 1);
        var fresh = await FreshlyDueAsync();
        var fake = new FakeBillingProvider { CancelSubscriptionResult = BillingResult<bool>.Unavailable() };
        using var host = StartHost(fake, new RecordingNoticeSender(), new FakeTimeProvider(s_now));

        // When
        await RunAsync(host);

        // Then — a provider that is down is called for one batch at most, not three: the reads past the batch are for
        // accounts stuck on a refusal, and the fresh account waits for a run the provider answers
        Assert.True(fake.CanceledSubscriptions.Count <= RunCustomerBillingCommandHandler.BatchSize,
            $"{fake.CanceledSubscriptions.Count} cancels were asked for.");
        Assert.Equal(CustomerAccountStatuses.PastDue, (await ReadAccountAsync(fresh.Id)).Status);
    }

    public static TheoryData<string> CancelOutcomes() => ["ok", "unavailable", "rejected"];

    [FunctionalTheory]
    [MemberData(nameof(CancelOutcomes))]
    public async Task GivenACancelOutcome_WhenGraceEnds_ThenTheStateIsReadOnlyAfterARefusal(string outcome)
    {
        // Given
        var subscription = NewId("sub");
        await GraceEndedAsync(subscription);
        var fake = new FakeBillingProvider
        {
            CancelSubscriptionResult = outcome switch
            {
                "ok" => BillingResult<bool>.Ok(true),
                "unavailable" => BillingResult<bool>.Unavailable(),
                _ => BillingResult<bool>.Rejected("refused")
            }
        };
        using var host = StartHost(fake, new RecordingNoticeSender(), new FakeTimeProvider(s_now));

        // When
        await RunAsync(host);

        // Then — only a refusal may be of a cancel that already happened (ruling F), so only a refusal is followed by
        // a read
        Assert.Equal(outcome == "rejected" ? 1 : 0, fake.SubscriptionStateReads.Count(x => x == subscription));
    }

    [FunctionalFact]
    public async Task GivenAHolderSuspendedForErasure_WhenGraceStarts_ThenNoEmail()
    {
        // Given — one holder whose erasure is under way, and one whose erasure request is blocked (NFR-12), which
        // suspends nothing (CustomerAccount.Frozen)
        var erasing = await InGraceAsync(s_now + s_grace);
        var blocked = await InGraceAsync(s_now + s_grace);
        await using (var context = db.CreateContext())
        {
            await context.Persons.Where(x => x.Id == erasing.PersonId).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.ErasureRequestedAt, s_now.AddDays(-1)));
            await context.Persons.Where(x => x.Id == blocked.PersonId).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.ErasureRequestedAt, s_now.AddDays(-1))
                .SetProperty(x => x.ErasureBlockedReason, "An unbilled scope they alone own."));
        }

        var sender = new RecordingNoticeSender();
        using var host = StartHost(new FakeBillingProvider(), sender, new FakeTimeProvider(s_now));

        // When
        var result = await RunAsync(host);

        // Then — the holder being erased is told nothing, as a gone holder isn't; the blocked one is told
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Empty(sender.To(await HolderEmailAsync(erasing)));
        Assert.Empty(await NoticesAsync(erasing.Id));
        Assert.Equal(CustomerNoticeKinds.GraceStarted, Assert.Single(sender.To(await HolderEmailAsync(blocked))).Kind);
    }

    [FunctionalFact]
    public async Task GivenAClaimReleasedByARunThatSuspended_WhenAnotherRunClaimsIt_ThenTheAccountIsLeftAsHandled()
    {
        // Given — a second run read the account as due while the first was canceling, and reaches its claim only
        // once the first has suspended the account and released the claim
        var subscription = NewId("sub");
        var account = await GraceEndedAsync(subscription);
        var fake = new FakeBillingProvider();
        var sender = new RecordingNoticeSender();
        var gate = new ClaimGate();
        var logs = new RecordingLogger<RunCustomerBillingCommandHandler>();
        using var host = StartHost(fake, sender, new FakeTimeProvider(s_now), logs: logs, configure: services =>
            services.AddScoped<ICustomerBillingClaims>(provider =>
                new GatedClaims(new CustomerBillingClaims(provider.GetRequiredService<AppDbContext>()), gate)));
        Task<DataOutput<RunCustomerBillingCommandOutput?>>? second = null;
        fake.WhileCancellingSubscription = async () =>
        {
            if (second is null && fake.CanceledSubscriptions.Contains(subscription))
            {
                second = RunAsync(host);
                await gate.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
        };

        // When — the first run finishes, then the second takes the released claim
        var first = await RunAsync(host);
        gate.Release.SetResult();
        Assert.NotNull(second);
        var secondResult = await second.WaitAsync(TimeSpan.FromSeconds(30));

        // Then — the second reads the account again under its claim and finds it handled, so it goes no further
        // (no cancel, no locked write that would read it as "restored"): one cancel, one suspension, one email
        Assert.True(first.Success, string.Join("; ", first.Errors));
        Assert.True(secondResult.Success, string.Join("; ", secondResult.Errors));
        Assert.Single(fake.CanceledSubscriptions, x => x == subscription);
        Assert.Equal(CustomerAccountStatuses.Suspended, (await ReadAccountAsync(account.Id)).Status);
        Assert.Equal(["CustomerAccountStatusChanged:pastDue->suspended"], await StatusChangesAsync(account.PublicId));
        Assert.Single(sender.To(await HolderEmailAsync(account)));
        Assert.DoesNotContain(logs.Entries,
            x => x.Level >= LogLevel.Warning && x.Message.Contains(account.PublicId.ToString()));
    }

    [FunctionalFact]
    public async Task GivenSuspendedWithFiveDaysLeft_WhenThePassRuns_ThenTheSevenDaysLeftEmailIsSent()
    {
        // Given — its deletion five days away, no reminder sent yet
        var account = await AccountAsync(x =>
        {
            x.Status = CustomerAccountStatuses.Suspended;
            x.SuspendedAt = s_now.AddDays(-85);
            x.DeletionDueAt = s_now.AddDays(5);
            x.LapseCause = LapseCauses.PaymentFailed;
        });
        var sender = new RecordingNoticeSender();
        using var host = StartHost(new FakeBillingProvider(), sender, new FakeTimeProvider(s_now));

        // When
        var result = await RunAsync(host);

        // Then — only the latest due, keyed by the suspension
        Assert.True(result.Success, string.Join("; ", result.Errors));
        var sent = Assert.Single(sender.To(await HolderEmailAsync(account)));
        Assert.Equal(CustomerNoticeKinds.DeletionSevenDaysLeft, sent.Kind);
        Assert.Equal(s_now.AddDays(5), sent.Date);
        Assert.Equal([s_now.AddDays(-85)], await CycleKeysAsync(account.Id, CustomerNoticeKinds.DeletionSevenDaysLeft));
    }

    [FunctionalFact]
    public async Task GivenADeletionPeriodOfThirtyDays_WhenThePassRuns_ThenNoThirtyDaysLeftEmailIsEverSent()
    {
        // Given — a configured deletion period of thirty days, the suspension just written
        var account = await AccountAsync(x =>
        {
            x.Status = CustomerAccountStatuses.Suspended;
            x.SuspendedAt = s_now;
            x.DeletionDueAt = s_now.AddDays(30);
            x.LapseCause = LapseCauses.PaymentFailed;
        });
        var sender = new RecordingNoticeSender();
        var clock = new FakeTimeProvider(s_now);
        using var host = StartHost(new FakeBillingProvider(), sender, clock, deletionDays: 30);

        // When — a run at the suspension, every few days, and with six days left
        foreach (var at in new[] { 0.0, 1, 5, 10, 20, 24 })
        {
            clock.SetUtcNow(s_now.AddDays(at));
            await RunAsync(host);
        }

        // Then
        Assert.Equal(
            [CustomerNoticeKinds.Suspended, CustomerNoticeKinds.DeletionSevenDaysLeft],
            sender.To(await HolderEmailAsync(account)).Select(x => x.Kind));
        Assert.DoesNotContain(CustomerNoticeKinds.DeletionThirtyDaysLeft, await NoticesAsync(account.Id));
    }

    /// <summary>Lets the first claim through, and holds the second until the test releases it.</summary>
    private sealed class ClaimGate
    {
        private int _claims;

        public TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task PassAsync()
        {
            if (Interlocked.Increment(ref _claims) == 2)
            {
                Arrived.SetResult();
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
        }
    }

    private sealed class GatedClaims(ICustomerBillingClaims inner, ClaimGate gate) : ICustomerBillingClaims
    {
        public async Task<IAsyncDisposable?> TryClaimAsync(long customerAccountId)
        {
            await gate.PassAsync();

            return await inner.TryClaimAsync(customerAccountId);
        }
    }

    /// <summary>Records every notice the pass asks to send, accepting it or not as the test says.</summary>
    private sealed class RecordingNoticeSender : ICustomerNoticeSender
    {
        private readonly ConcurrentQueue<(string Email, CustomerNoticeContent Content)> _sent = new();

        public bool Accepts { get; init; } = true;

        public IReadOnlyList<CustomerNoticeContent> To(string email) =>
            [.. _sent.Where(x => x.Email == email).Select(x => x.Content)];

        public Task<bool> SendAsync(string email, CustomerNoticeContent content)
        {
            _sent.Enqueue((email, content));

            return Task.FromResult(Accepts);
        }
    }
}
