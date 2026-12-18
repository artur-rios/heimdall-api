using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ArturRios.Billing;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using BillingCycles = ArturRios.Heimdall.Domain.Enums.BillingCycles;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for POST /api/customer-account/checkout (UC-76, FR-BI-14): a Scope Admin asks for a checkout of
// a plan and cycle; the provider answers its address. The price is the provider's configuration, never the
// caller's: only the plan code and the cycle are read. Nothing of ours changes, and no test reaches a provider.
[Collection(nameof(FunctionalCollection))]
public class CustomerAccountCheckoutTests(PostgresFixture db)
{
    private const string Route = "/api/customer-account/checkout";

    private static WebApiHost<Program> StartHost(FakeBillingProvider fake, bool billingOn = true)
    {
        var options = new WebApiHostOptions
        {
            EnvironmentName = "local",
            ConfigureServices = services => services.AddSingleton<IBillingProvider>(fake)
        };

        return WebApiHost<Program>.Start(billingOn ? options.Enable() : options);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(
        WebApiHost<Program> host, string token, string json)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Route)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await host.Client.SendAsync(request);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        return (response.StatusCode, document.RootElement.Clone());
    }

    private static string Body(string plan, string cycle) => $$"""{"plan":"{{plan}}","cycle":"{{cycle}}"}""";

    private static string[] Errors(JsonElement body) =>
        [.. body.GetProperty("errors").EnumerateArray().Select(x => x.GetString()!)];

    private async Task<(CustomerAccount Account, string Token)> HolderAsync(
        Action<CustomerAccount>? change = null, long? planId = null,
        CustomerAccountStatuses status = CustomerAccountStatuses.NoPlan)
    {
        var (account, token, _) = await HolderAndPersonAsync(change, planId, status);

        return (account, token);
    }

    private async Task<(CustomerAccount Account, string Token, Person Holder)> HolderAndPersonAsync(
        Action<CustomerAccount>? change = null, long? planId = null,
        CustomerAccountStatuses status = CustomerAccountStatuses.NoPlan)
    {
        var account = await CustomerSeeds.AccountAsync(db, planId, status);
        var holder = await CustomerSeeds.HolderAsync(db, account);

        if (change is not null)
        {
            await using var context = db.CreateContext();
            context.Attach(account);
            change(account);
            await context.SaveChangesAsync();
        }

        return (account, TestTokens.For(holder.PublicId, (int)Roles.ScopeAdmin), holder);
    }

    private async Task<CustomerAccount> ReloadAsync(CustomerAccount account)
    {
        await using var context = db.CreateContext();
        return await context.CustomerAccounts.AsNoTracking().SingleAsync(x => x.Id == account.Id);
    }

    [FunctionalFact]
    public async Task GivenANoPlanAccount_WhenCheckingOutGrowthYearly_ThenTheProviderIsAskedForGrowthYearlyForThisAccount()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (account, token) = await HolderAsync();

        var (status, body) = await PostAsync(host, token, Body("growth", "yearly"));

        Assert.Equal(HttpStatusCode.OK, status);
        var request = Assert.Single(fake.Checkouts);
        Assert.Equal("growth", request.Code);
        Assert.Equal(BillingCycles.Yearly, request.Cycle?.ToDomain());
        Assert.Equal(account.PublicId.ToString(), request.Reference);
        Assert.Null(request.CustomerId);
        var data = body.GetProperty("data");
        Assert.Equal("https://checkout.test/checkout?_ptxn=txn_test", data.GetProperty("checkoutUrl").GetString());
        Assert.Equal(account.PublicId, data.GetProperty("id").GetGuid());
        Assert.Equal(account.Id, (await ReloadAsync(account)).Id);
    }

    [FunctionalFact]
    public async Task GivenAKnownBillingCustomer_WhenCheckingOut_ThenTheCustomerIdIsSent()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (_, token) = await HolderAsync(a =>
        {
            a.BillingCustomerId = "ctm_known";
            a.BillingProvider = fake.Name;
        });

        var (status, _) = await PostAsync(host, token, Body("starter", "monthly"));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("ctm_known", Assert.Single(fake.Checkouts).CustomerId);
    }

    [FunctionalFact]
    public async Task GivenIdsAProviderNoLongerConfiguredGave_WhenCheckingOut_ThenAllowedAndNoCustomerIdIsSent()
    {
        // Given a customer and a subscription the previous provider gave, which the configured one knows nothing of
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (_, token) = await HolderAsync(
            a =>
            {
                a.BillingCustomerId = "ctm_retired";
                a.BillingSubscriptionId = $"sub_retired_{Guid.NewGuid():N}";
                a.BillingProvider = "retired";
            },
            Plan.StarterId, CustomerAccountStatuses.Active);

        // When
        var (status, _) = await PostAsync(host, token, Body("starter", "monthly"));

        // Then — not SubscriptionExists, and the old customer id is not sent to the new provider
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Null(Assert.Single(fake.Checkouts).CustomerId);
    }

    [FunctionalFact]
    public async Task GivenAPastDueAccountWithoutSubscription_WhenCheckingOut_ThenAllowed()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (_, token) = await HolderAsync(planId: Plan.StarterId, status: CustomerAccountStatuses.PastDue);

        var (status, _) = await PostAsync(host, token, Body("starter", "monthly"));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Single(fake.Checkouts);
    }

    [FunctionalFact]
    public async Task GivenAComplimentaryAccountWithAnEndDate_WhenCheckingOut_ThenAllowed()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (_, token) = await HolderAsync(
            a =>
            {
                a.IsComplimentary = true;
                a.ComplimentaryUntil = DateTime.UtcNow.AddDays(30);
            },
            Plan.StarterId, CustomerAccountStatuses.Active);

        var (status, _) = await PostAsync(host, token, Body("scale", "yearly"));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Single(fake.Checkouts);
    }

    [FunctionalFact]
    public async Task GivenAComplimentaryAccountWithNoEnd_WhenCheckingOut_Then409NothingToPay()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (_, token) = await HolderAsync(
            a => a.IsComplimentary = true, Plan.StarterId, CustomerAccountStatuses.Active);

        var (status, body) = await PostAsync(host, token, Body("starter", "monthly"));

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal([CustomerAccountMessages.NothingToPay], Errors(body));
        Assert.Empty(fake.Checkouts);
    }

    // AF-76l (FR-BI-14): the holder's email goes to the provider, which would join a customer it already knows by
    // that email; only a proven address may do so. An email changed since it was verified is unverified again.
    [FunctionalFact]
    public async Task GivenAHolderWhoseEmailIsNotVerified_WhenCheckingOut_Then409EmailNotVerifiedAndTheProviderIsNotAsked()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (account, token, holder) = await HolderAndPersonAsync();
        await using (var context = db.CreateContext())
        {
            await context.Persons.Where(x => x.Id == holder.Id)
                .ExecuteUpdateAsync(x => x.SetProperty(p => p.EmailVerified, false));
        }

        var (status, body) = await PostAsync(host, token, Body("starter", "monthly"));

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal([CustomerAccountMessages.EmailNotVerified], Errors(body));
        Assert.Empty(fake.Checkouts);
        Assert.Null((await ReloadAsync(account)).PendingCheckoutIdAt(fake.Name));
    }

    [FunctionalFact]
    public async Task GivenALiveSubscription_WhenCheckingOut_Then409SubscriptionExists()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (_, token) = await HolderAsync(
            a =>
            {
                a.BillingSubscriptionId = $"sub_live_{Guid.NewGuid():N}";
                a.BillingProvider = fake.Name;
            },
            Plan.StarterId, CustomerAccountStatuses.Active);

        var (status, body) = await PostAsync(host, token, Body("starter", "monthly"));

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal([CustomerAccountMessages.SubscriptionExists], Errors(body));
        Assert.Empty(fake.Checkouts);
    }

    [FunctionalFact]
    public async Task GivenASuspendedAccountHoldingItsSubscription_WhenCheckingOut_Then409SubscriptionExists()
    {
        // Moneta suspended it for an unpaid bill and keeps the subscription: a second one would charge twice.
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (_, token) = await HolderAsync(
            a =>
            {
                a.BillingSubscriptionId = $"sub_suspended_{Guid.NewGuid():N}";
                a.BillingProvider = fake.Name;
                a.SuspendedAt = DateTime.UtcNow.AddDays(-1);
                a.LapseCause = LapseCauses.PaymentFailed;
            },
            Plan.StarterId, CustomerAccountStatuses.Suspended);

        var (status, body) = await PostAsync(host, token, Body("starter", "monthly"));

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal([CustomerAccountMessages.SubscriptionExists], Errors(body));
        Assert.Empty(fake.Checkouts);
    }

    [FunctionalFact]
    public async Task GivenACheckout_WhenStarted_ThenTheAccountRemembersItsIdAndProvider()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (account, token) = await HolderAsync();

        var (status, _) = await PostAsync(host, token, Body("starter", "monthly"));

        Assert.Equal(HttpStatusCode.OK, status);
        var after = await ReloadAsync(account);
        Assert.Equal("txn_test", after.PendingCheckoutId);
        Assert.NotNull(after.PendingCheckoutAt);
        Assert.Equal(fake.Name, after.PendingCheckoutProvider);
        Assert.Empty(fake.CheckoutStateReads);
    }

    [FunctionalFact]
    public async Task GivenAPaidPreviousCheckout_WhenCheckingOut_Then409PaymentBeingConfirmedAndNoNewCheckout()
    {
        var fake = new FakeBillingProvider { CheckoutStateResult = FakeBillingProvider.CheckoutState(CheckoutStates.Paid) };
        using var host = StartHost(fake);
        var (account, token) = await HolderAsync(a => a.RecordCheckout(fake.Name, "txn_paid", DateTime.UtcNow));

        var (status, body) = await PostAsync(host, token, Body("starter", "monthly"));

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal([CustomerAccountMessages.PaymentBeingConfirmed], Errors(body));
        Assert.Equal(["txn_paid"], fake.CheckoutStateReads);
        Assert.Empty(fake.CanceledCheckouts);
        Assert.Empty(fake.Checkouts);
        Assert.Equal("txn_paid", (await ReloadAsync(account)).PendingCheckoutId);
    }

    [FunctionalFact]
    public async Task GivenAnOpenPreviousCheckout_WhenCheckingOut_ThenItIsCanceledAndANewOneStarts()
    {
        var fake = new FakeBillingProvider { CheckoutStateResult = FakeBillingProvider.CheckoutState(CheckoutStates.Open) };
        using var host = StartHost(fake);
        var (account, token) = await HolderAsync(a => a.RecordCheckout(fake.Name, "txn_open", DateTime.UtcNow));

        var (status, _) = await PostAsync(host, token, Body("growth", "yearly"));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["txn_open"], fake.CanceledCheckouts);
        Assert.Single(fake.Checkouts);
        Assert.Equal("txn_test", (await ReloadAsync(account)).PendingCheckoutId);
    }

    [FunctionalFact]
    public async Task GivenAClosedPreviousCheckout_WhenCheckingOut_ThenANewOneStartsWithoutCanceling()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (account, token) = await HolderAsync(a => a.RecordCheckout(fake.Name, "txn_closed", DateTime.UtcNow));

        var (status, _) = await PostAsync(host, token, Body("starter", "monthly"));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["txn_closed"], fake.CheckoutStateReads);
        Assert.Empty(fake.CanceledCheckouts);
        Assert.Single(fake.Checkouts);
        Assert.Equal("txn_test", (await ReloadAsync(account)).PendingCheckoutId);
    }

    [FunctionalFact]
    public async Task GivenAPreviousCheckoutOfAnotherProvider_WhenCheckingOut_ThenItIsNeitherReadNorCanceled()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (account, token) = await HolderAsync(a => a.RecordCheckout("retired", "txn_retired", DateTime.UtcNow));

        var (status, _) = await PostAsync(host, token, Body("starter", "monthly"));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Empty(fake.CheckoutStateReads);
        Assert.Empty(fake.CanceledCheckouts);
        var after = await ReloadAsync(account);
        Assert.Equal("txn_test", after.PendingCheckoutId);
        Assert.Equal(fake.Name, after.PendingCheckoutProvider);
    }

    [FunctionalFact]
    public async Task GivenTheSubscriptionArrivingWhileACheckoutIsCreated_WhenCheckingOut_Then409AndTheActivationStands()
    {
        // Given — an earlier checkout's subscription is applied while this request talks to the provider
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (account, token) = await HolderAsync();
        var subscription = $"sub_raced_{Guid.NewGuid():N}";
        fake.WhileCreatingCheckout = async () =>
        {
            await using var context = db.CreateContext();
            var stored = await context.CustomerAccounts.SingleAsync(x => x.Id == account.Id);
            stored.Status = CustomerAccountStatuses.Active;
            stored.PlanId = Plan.GrowthId;
            stored.BillingSubscriptionId = subscription;
            stored.BillingProvider = fake.Name;
            stored.LastBillingEventAt = DateTime.UtcNow;
            stored.UpdatedAt = DateTime.UtcNow;
            await context.SaveChangesAsync();
        };

        // When
        var (status, body) = await PostAsync(host, token, Body("starter", "monthly"));

        // Then — the new checkout is canceled at the provider, and the paid activation is not written over
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal([CustomerAccountMessages.CheckoutInterrupted], Errors(body));
        Assert.Equal(["txn_test"], fake.CanceledCheckouts);
        var after = await ReloadAsync(account);
        Assert.Equal(CustomerAccountStatuses.Active, after.Status);
        Assert.Equal(Plan.GrowthId, after.PlanId);
        Assert.Equal(subscription, after.BillingSubscriptionId);
        Assert.Null(after.PendingCheckoutId);
    }

    [FunctionalFact]
    public async Task GivenAnotherCheckoutStartedAtTheSameTime_WhenCheckingOut_Then409AndOnlyTheOtherIsKept()
    {
        // Given — a second request (a double click, another tab) records its checkout first
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (account, token) = await HolderAsync();
        fake.WhileCreatingCheckout = async () =>
        {
            await using var context = db.CreateContext();
            var stored = await context.CustomerAccounts.SingleAsync(x => x.Id == account.Id);
            stored.RecordCheckout(fake.Name, "txn_other", DateTime.UtcNow);
            stored.UpdatedAt = DateTime.UtcNow;
            await context.SaveChangesAsync();
        };

        // When
        var (status, body) = await PostAsync(host, token, Body("starter", "monthly"));

        // Then — this one is canceled, so only one checkout can be paid
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal([CustomerAccountMessages.CheckoutInterrupted], Errors(body));
        Assert.Equal(["txn_test"], fake.CanceledCheckouts);
        Assert.Equal("txn_other", (await ReloadAsync(account)).PendingCheckoutId);
    }

    [FunctionalTheory]
    [InlineData("read-unavailable")]
    [InlineData("read-rejected")]
    [InlineData("cancel-unavailable")]
    [InlineData("cancel-rejected")]
    public async Task GivenTheStateReadOrTheCancelFailing_WhenCheckingOut_Then503AndNoNewCheckout(string failure)
    {
        var fake = new FakeBillingProvider
        {
            CheckoutStateResult = failure switch
            {
                "read-unavailable" => BillingResult<CheckoutStatus>.Unavailable(),
                "read-rejected" => BillingResult<CheckoutStatus>.Rejected("forbidden"),
                _ => FakeBillingProvider.CheckoutState(CheckoutStates.Open)
            },
            CancelCheckoutResult = failure == "cancel-rejected"
                ? BillingResult<CheckoutCancellation>.Rejected("transaction_status_cannot_be_changed")
                : failure == "cancel-unavailable"
                    ? BillingResult<CheckoutCancellation>.Unavailable()
                    : FakeBillingProvider.CheckoutCancelled(CheckoutCancellationStates.Canceled)
        };
        using var host = StartHost(fake);
        var (account, token) = await HolderAsync(a => a.RecordCheckout(fake.Name, "txn_prior", DateTime.UtcNow));

        var (status, body) = await PostAsync(host, token, Body("starter", "monthly"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal([CustomerAccountMessages.BillingUnavailable], Errors(body));
        Assert.Empty(fake.Checkouts);
        Assert.Equal("txn_prior", (await ReloadAsync(account)).PendingCheckoutId);
    }

    [FunctionalFact]
    public async Task GivenAScopeAdminWithoutAnAccount_WhenCheckingOut_Then404NoCustomerAccount()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin);

        var (status, body) = await PostAsync(
            host, TestTokens.For(person.PublicId, (int)Roles.ScopeAdmin), Body("starter", "monthly"));

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal([CustomerAccountMessages.NoCustomerAccount], Errors(body));
        Assert.Empty(fake.Checkouts);
    }

    [FunctionalTheory]
    [InlineData("""{"plan":"platinum","cycle":"monthly"}""", CustomerAccountMessages.PlanUnknown)]
    [InlineData("""{"cycle":"monthly"}""", CustomerAccountMessages.PlanUnknown)]
    [InlineData("""{"plan":"starter","cycle":"weekly"}""", CustomerAccountMessages.CycleUnknown)]
    [InlineData("""{"plan":"starter"}""", CustomerAccountMessages.CycleUnknown)]
    public async Task GivenAnUnknownPlanOrCycle_WhenCheckingOut_Then400(string json, string message)
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (_, token) = await HolderAsync();

        var (status, body) = await PostAsync(host, token, json);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains(message, Errors(body));
        Assert.Empty(fake.Checkouts);
    }

    [FunctionalFact]
    public async Task GivenExtraBodyFields_WhenCheckingOut_ThenTheyAreIgnored()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (account, token) = await HolderAsync();
        var json = $$"""
            {"plan":" Starter ","cycle":" Monthly","priceId":"pri_cheap","amount":1,"customerId":"ctm_other",
             "accountId":"{{Guid.NewGuid()}}","actingPersonId":"{{Guid.NewGuid()}}","actingRole":1}
            """;

        var (status, _) = await PostAsync(host, token, json);

        Assert.Equal(HttpStatusCode.OK, status);
        var request = Assert.Single(fake.Checkouts);
        Assert.Equal("starter", request.Code);
        Assert.Equal(BillingCycles.Monthly, request.Cycle?.ToDomain());
        Assert.Equal(account.PublicId.ToString(), request.Reference);
        Assert.Null(request.CustomerId);
    }

    [FunctionalFact]
    public async Task GivenBillingOff_WhenCheckingOut_Then503AndTheProviderIsNotCalled()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake, billingOn: false);
        var (_, token) = await HolderAsync();

        var (status, body) = await PostAsync(host, token, Body("starter", "monthly"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal([CustomerAccountMessages.BillingUnavailable], Errors(body));
        Assert.Empty(fake.Checkouts);
    }

    [FunctionalTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenTheProviderUnavailableOrRejecting_WhenCheckingOut_Then503AndTheAccountIsUnchanged(bool rejects)
    {
        var fake = new FakeBillingProvider
        {
            CheckoutResult = rejects
                ? BillingResult<CheckoutSession>.Rejected("forbidden")
                : BillingResult<CheckoutSession>.Unavailable()
        };
        using var host = StartHost(fake);
        var (account, token) = await HolderAsync(a =>
        {
            a.BillingCustomerId = "ctm_known";
            a.BillingProvider = fake.Name;
        });
        var before = await ReloadAsync(account);

        var (status, body) = await PostAsync(host, token, Body("starter", "monthly"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal([CustomerAccountMessages.BillingUnavailable], Errors(body));
        Assert.Single(fake.Checkouts);
        var after = await ReloadAsync(account);
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.PlanId, after.PlanId);
        Assert.Equal(before.BillingCustomerId, after.BillingCustomerId);
        Assert.Equal(before.BillingSubscriptionId, after.BillingSubscriptionId);
        Assert.Null(after.PendingCheckoutId);
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);
    }

    [FunctionalFact]
    public async Task GivenAUser_WhenCheckingOut_Then403()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var person = await Seeds.PersonAsync(db, Roles.User);

        var (status, _) = await PostAsync(
            host, TestTokens.For(person.PublicId, (int)Roles.User), Body("starter", "monthly"));

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Empty(fake.Checkouts);
    }

    [FunctionalFact]
    public async Task GivenACheckout_WhenAudited_ThenTheEntryTargetsTheAccount()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (account, token) = await HolderAsync();

        var (status, _) = await PostAsync(host, token, Body("starter", "yearly"));

        Assert.Equal(HttpStatusCode.OK, status);
        await using var context = db.CreateContext();
        var entry = await context.AuditLogs.AsNoTracking().SingleAsync(
            a => a.Action == nameof(StartCheckoutCommand) && a.TargetId == account.PublicId);
        Assert.True(entry.Succeeded);
    }

    // FR-BI-14: a first checkout sends the holder's email, so the provider's customer is created with it; a known
    // customer is named by its id instead, and the email is not sent again.
    [FunctionalFact]
    public async Task GivenAccountWithoutProviderCustomer_WhenCheckoutStarts_ThenHolderEmailIsSent()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (account, token, holder) = await HolderAndPersonAsync();

        var (status, _) = await PostAsync(host, token, Body("starter", "monthly"));

        Assert.Equal(HttpStatusCode.OK, status);
        var request = Assert.Single(fake.Checkouts);
        Assert.Equal(holder.Email, request.CustomerEmail);
        Assert.Null(request.CustomerId);
        Assert.Equal(account.PublicId.ToString(), request.Reference);
        Assert.Equal(CheckoutStyles.Hosted, request.Style);
        Assert.Equal(1, request.Quantity);
    }

    [FunctionalFact]
    public async Task GivenAccountWithProviderCustomer_WhenCheckoutStarts_ThenCustomerIdIsSentAndNoEmail()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (_, token) = await HolderAsync(a =>
        {
            a.BillingCustomerId = "cus_known";
            a.BillingProvider = fake.Name;
        });

        var (status, _) = await PostAsync(host, token, Body("growth", "monthly"));

        Assert.Equal(HttpStatusCode.OK, status);
        var request = Assert.Single(fake.Checkouts);
        Assert.Equal("cus_known", request.CustomerId);
        Assert.Null(request.CustomerEmail);
    }

    // AF-76j: a previous checkout being processed is as good as paid: no second one starts.
    [FunctionalFact]
    public async Task GivenPreviousCheckoutProcessing_WhenCheckoutStarts_ThenConflictPaymentBeingConfirmed()
    {
        var fake = new FakeBillingProvider
        {
            CheckoutStateResult = FakeBillingProvider.CheckoutState(CheckoutStates.Processing)
        };
        using var host = StartHost(fake);
        var (_, token) = await HolderAsync(a => a.RecordCheckout(fake.Name, "chk_processing", DateTime.UtcNow));

        var (status, body) = await PostAsync(host, token, Body("starter", "monthly"));

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal([CustomerAccountMessages.PaymentBeingConfirmed], Errors(body));
        Assert.Empty(fake.CanceledCheckouts);
        Assert.Empty(fake.Checkouts);
    }

    [FunctionalFact]
    public async Task GivenPreviousCheckoutOpenAndCancelAnswersAlreadyPaid_WhenCheckoutStarts_ThenConflict()
    {
        var fake = new FakeBillingProvider
        {
            CheckoutStateResult = FakeBillingProvider.CheckoutState(CheckoutStates.Open),
            CancelCheckoutResult = FakeBillingProvider.CheckoutCancelled(CheckoutCancellationStates.AlreadyPaid)
        };
        using var host = StartHost(fake);
        var (_, token) = await HolderAsync(a => a.RecordCheckout(fake.Name, "chk_paid_meanwhile", DateTime.UtcNow));

        var (status, body) = await PostAsync(host, token, Body("starter", "monthly"));

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal([CustomerAccountMessages.PaymentBeingConfirmed], Errors(body));
        Assert.Empty(fake.Checkouts);
    }

    [FunctionalFact]
    public async Task GivenPreviousCheckoutOpenAndNotCancelable_WhenCheckoutStarts_ThenServiceUnavailable()
    {
        var fake = new FakeBillingProvider
        {
            CheckoutStateResult = FakeBillingProvider.CheckoutState(CheckoutStates.Open),
            CancelCheckoutResult = FakeBillingProvider.CheckoutCancelled(CheckoutCancellationStates.NotCancelable)
        };
        using var host = StartHost(fake);
        var (_, token) = await HolderAsync(a => a.RecordCheckout(fake.Name, "chk_locked", DateTime.UtcNow));

        var (status, body) = await PostAsync(host, token, Body("starter", "monthly"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal([CustomerAccountMessages.BillingUnavailable], Errors(body));
        Assert.Empty(fake.Checkouts);
    }

    [FunctionalFact]
    public async Task GivenPreviousCheckoutOpenAndAlreadyExpired_WhenCheckoutStarts_ThenANewOneStarts()
    {
        var fake = new FakeBillingProvider
        {
            CheckoutStateResult = FakeBillingProvider.CheckoutState(CheckoutStates.Open),
            CancelCheckoutResult = FakeBillingProvider.CheckoutCancelled(CheckoutCancellationStates.AlreadyExpired)
        };
        using var host = StartHost(fake);
        var (_, token) = await HolderAsync(a => a.RecordCheckout(fake.Name, "chk_expired_meanwhile", DateTime.UtcNow));

        var (status, _) = await PostAsync(host, token, Body("starter", "monthly"));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Single(fake.Checkouts);
    }

    // One idempotency key per user action: a retry of one call is applied once, and two actions never collide.
    [FunctionalFact]
    public async Task GivenTwoCheckouts_WhenStarted_ThenEachCarriesItsOwnIdempotencyKey()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (_, first) = await HolderAsync();
        var (_, second) = await HolderAsync();

        await PostAsync(host, first, Body("starter", "monthly"));
        await PostAsync(host, second, Body("starter", "monthly"));

        var keys = fake.IdempotencyKeys.ToList();
        Assert.Equal(2, keys.Count);
        Assert.All(keys, key => Assert.False(string.IsNullOrWhiteSpace(key)));
        Assert.NotEqual(keys[0], keys[1]);
    }
}
