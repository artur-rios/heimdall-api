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

// Functional tests for PUT /api/customer-account/plan (UC-77, FR-BI-15): a Scope Admin with a subscription asks to
// move it to another plan or cycle. The provider is told; the account is unchanged until its event arrives
// (UC-79). Only the plan code and the cycle are read, and no test reaches a provider.
[Collection(nameof(FunctionalCollection))]
public class CustomerAccountChangePlanTests(PostgresFixture db)
{
    private const string Route = "/api/customer-account/plan";

    private static WebApiHost<Program> StartHost(FakeBillingProvider fake, bool billingOn = true)
    {
        var options = new WebApiHostOptions
        {
            EnvironmentName = "local",
            ConfigureServices = services => services.AddSingleton<IBillingProvider>(fake)
        };

        return WebApiHost<Program>.Start(billingOn ? options.Enable() : options);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PutAsync(
        WebApiHost<Program> host, string token, string json)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, Route)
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

    private static string[] Messages(JsonElement body) =>
        [.. body.GetProperty("messages").EnumerateArray().Select(x => x.GetString()!)];

    private async Task<(CustomerAccount Account, string Token)> SubscriberAsync(
        BillingCycles cycle = BillingCycles.Monthly, long planId = Plan.StarterId, string? subscriptionId = null,
        string provider = BillingOptions.FakeProvider)
    {
        var account = await CustomerSeeds.AccountAsync(db, planId, CustomerAccountStatuses.Active);
        var holder = await CustomerSeeds.HolderAsync(db, account);
        await using var context = db.CreateContext();
        context.Attach(account);
        subscriptionId ??= $"sub_{Guid.NewGuid():N}";
        account.BillingSubscriptionId = subscriptionId;
        account.BillingProvider = provider;
        account.BillingCycle = cycle;
        await context.SaveChangesAsync();

        return (account, TestTokens.For(holder.PublicId, (int)Roles.ScopeAdmin));
    }

    private async Task<CustomerAccount> ReloadAsync(CustomerAccount account)
    {
        await using var context = db.CreateContext();
        return await context.CustomerAccounts.AsNoTracking().SingleAsync(x => x.Id == account.Id);
    }

    [FunctionalFact]
    public async Task GivenASubscriptionOnStarterMonthly_WhenChangingToScaleMonthly_Then202AndTheProviderIsAskedForScaleMonthly()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (account, token) = await SubscriberAsync();

        var (status, body) = await PutAsync(host, token, Body("scale", "monthly"));

        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Contains(CustomerAccountMessages.PlanChangeRequested, Messages(body));
        var change = Assert.Single(fake.PlanChanges);
        Assert.Equal(account.BillingSubscriptionId, change.SubscriptionId);
        Assert.Equal("scale", change.PlanCode);
        Assert.Equal(BillingCycles.Monthly, change.Cycle.ToDomain());
        Assert.Equal(account.PublicId, body.GetProperty("data").GetProperty("id").GetGuid());
    }

    [FunctionalFact]
    public async Task GivenAChange_WhenAnswered_ThenTheAccountsPlanIsUnchangedUntilTheEvent()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (account, token) = await SubscriberAsync();
        var before = await ReloadAsync(account);

        var (status, _) = await PutAsync(host, token, Body("Scale", " Yearly "));

        Assert.Equal(HttpStatusCode.Accepted, status);
        var after = await ReloadAsync(account);
        Assert.Equal(before.PlanId, after.PlanId);
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.BillingCycle, after.BillingCycle);
        Assert.Equal(before.BillingSubscriptionId, after.BillingSubscriptionId);
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);
        Assert.Equal(BillingCycles.Yearly, Assert.Single(fake.PlanChanges).Cycle.ToDomain());
    }

    [FunctionalFact]
    public async Task GivenTheAccountsOwnPlanAndCycle_WhenChanging_Then202KeptAndTheProviderIsAsked()
    {
        // A smaller plan chosen earlier waits for the renewal while the account still shows its current one: asking
        // the provider for the current terms again is how the customer drops it (Moneta's rule).
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (account, token) = await SubscriberAsync();

        var (status, body) = await PutAsync(host, token, Body("starter", "monthly"));

        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Contains(CustomerAccountMessages.PlanChangeKept, Messages(body));
        var change = Assert.Single(fake.PlanChanges);
        Assert.Equal((account.BillingSubscriptionId, "starter"), (change.SubscriptionId, change.PlanCode));
    }

    [FunctionalFact]
    public async Task GivenASuspendedAccountHoldingItsSubscription_WhenChanging_Then409PayTheOpenBillFirst()
    {
        // Moneta suspended it for an unpaid bill: a dearer plan would be charged while the account stays suspended.
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (account, token) = await SubscriberAsync();
        await using (var context = db.CreateContext())
        {
            context.Attach(account);
            account.Status = CustomerAccountStatuses.Suspended;
            account.SuspendedAt = DateTime.UtcNow.AddDays(-1);
            account.LapseCause = LapseCauses.PaymentFailed;
            await context.SaveChangesAsync();
        }

        var (status, body) = await PutAsync(host, token, Body("growth", "monthly"));

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal([CustomerAccountMessages.PayTheOpenBillFirst], Errors(body));
        Assert.Empty(fake.PlanChanges);
    }

    [FunctionalFact]
    public async Task GivenMonthly_WhenChangingToTheSamePlanYearly_Then202()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (_, token) = await SubscriberAsync();

        var (status, _) = await PutAsync(host, token, Body("starter", "yearly"));

        Assert.Equal(HttpStatusCode.Accepted, status);
        var change = Assert.Single(fake.PlanChanges);
        Assert.Equal("starter", change.PlanCode);
        Assert.Equal(BillingCycles.Yearly, change.Cycle.ToDomain());
    }

    [FunctionalFact]
    public async Task GivenASubscriptionAProviderNoLongerConfiguredGave_WhenChanging_Then409NoSubscription()
    {
        // Given a subscription the previous provider gave: the configured one can't change it
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (_, token) = await SubscriberAsync(provider: "retired");

        // When
        var (status, body) = await PutAsync(host, token, Body("scale", "monthly"));

        // Then
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal([CustomerAccountMessages.NoSubscription], Errors(body));
        Assert.Empty(fake.PlanChanges);
    }

    [FunctionalFact]
    public async Task GivenNoSubscription_WhenChanging_Then409NoSubscription()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var account = await CustomerSeeds.AccountAsync(db, null, CustomerAccountStatuses.NoPlan);
        var holder = await CustomerSeeds.HolderAsync(db, account);

        var (status, body) = await PutAsync(
            host, TestTokens.For(holder.PublicId, (int)Roles.ScopeAdmin), Body("starter", "monthly"));

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal([CustomerAccountMessages.NoSubscription], Errors(body));
        Assert.Empty(fake.PlanChanges);
    }

    [FunctionalFact]
    public async Task GivenAScopeAdminWithoutAnAccount_WhenChanging_Then404NoCustomerAccount()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin);

        var (status, body) = await PutAsync(
            host, TestTokens.For(person.PublicId, (int)Roles.ScopeAdmin), Body("starter", "monthly"));

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal([CustomerAccountMessages.NoCustomerAccount], Errors(body));
        Assert.Empty(fake.PlanChanges);
    }

    [FunctionalTheory]
    [InlineData("""{"plan":"platinum","cycle":"monthly"}""", CustomerAccountMessages.PlanUnknown)]
    [InlineData("""{"cycle":"monthly"}""", CustomerAccountMessages.PlanUnknown)]
    [InlineData("""{"plan":" ","cycle":"monthly"}""", CustomerAccountMessages.PlanUnknown)]
    [InlineData("""{"plan":"starter","cycle":"weekly"}""", CustomerAccountMessages.CycleUnknown)]
    [InlineData("""{"plan":"starter"}""", CustomerAccountMessages.CycleUnknown)]
    public async Task GivenAnUnknownPlanOrCycle_WhenChanging_Then400(string json, string message)
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (_, token) = await SubscriberAsync();

        var (status, body) = await PutAsync(host, token, json);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains(message, Errors(body));
        Assert.Empty(fake.PlanChanges);
    }

    [FunctionalFact]
    public async Task GivenExtraBodyFields_WhenChanging_ThenTheyAreIgnored()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (_, token) = await SubscriberAsync(subscriptionId: "sub_mine");
        var json = $$"""
            {"plan":" Growth","cycle":"Monthly","priceId":"pri_cheap","amount":1,"subscriptionId":"sub_other",
             "accountId":"{{Guid.NewGuid()}}","actingPersonId":"{{Guid.NewGuid()}}","actingRole":1}
            """;

        var (status, _) = await PutAsync(host, token, json);

        Assert.Equal(HttpStatusCode.Accepted, status);
        var change = Assert.Single(fake.PlanChanges);
        Assert.Equal("sub_mine", change.SubscriptionId);
        Assert.Equal("growth", change.PlanCode);
    }

    [FunctionalFact]
    public async Task GivenTheProviderRejects_WhenChanging_Then409PlanChangeRefused()
    {
        var fake = new FakeBillingProvider { ChangePlanResult = BillingResult<bool>.Rejected("subscription_payment_failed") };
        using var host = StartHost(fake);
        var (account, token) = await SubscriberAsync();
        var before = await ReloadAsync(account);

        var (status, body) = await PutAsync(host, token, Body("scale", "yearly"));

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal([CustomerAccountMessages.PlanChangeRefused], Errors(body));
        Assert.Single(fake.PlanChanges);
        Assert.Equal(before.UpdatedAt, (await ReloadAsync(account)).UpdatedAt);
    }

    [FunctionalFact]
    public async Task GivenTheProviderUnavailable_WhenChanging_Then503()
    {
        var fake = new FakeBillingProvider { ChangePlanResult = BillingResult<bool>.Unavailable() };
        using var host = StartHost(fake);
        var (_, token) = await SubscriberAsync();

        var (status, body) = await PutAsync(host, token, Body("scale", "yearly"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal([CustomerAccountMessages.BillingUnavailable], Errors(body));
        Assert.Single(fake.PlanChanges);
    }

    [FunctionalFact]
    public async Task GivenBillingOff_WhenChanging_Then503()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake, billingOn: false);
        var (_, token) = await SubscriberAsync();

        var (status, body) = await PutAsync(host, token, Body("scale", "monthly"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal([CustomerAccountMessages.BillingUnavailable], Errors(body));
        Assert.Empty(fake.PlanChanges);
    }

    [FunctionalFact]
    public async Task GivenASmallerPlanWhileOverItsLimits_WhenChanging_Then202()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (account, token) = await SubscriberAsync(planId: Plan.ScaleId);
        // Starter allows one scope: the account holds two.
        await CustomerSeeds.BilledScopeAsync(db, account);
        await CustomerSeeds.BilledScopeAsync(db, account);

        var (status, _) = await PutAsync(host, token, Body("starter", "monthly"));

        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Equal("starter", Assert.Single(fake.PlanChanges).PlanCode);
    }

    [FunctionalFact]
    public async Task GivenAUser_WhenChanging_Then403()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var person = await Seeds.PersonAsync(db, Roles.User);

        var (status, _) = await PutAsync(
            host, TestTokens.For(person.PublicId, (int)Roles.User), Body("scale", "monthly"));

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Empty(fake.PlanChanges);
    }

    [FunctionalFact]
    public async Task GivenAChange_WhenAudited_ThenTheEntryTargetsTheAccount()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (account, token) = await SubscriberAsync();

        var (status, _) = await PutAsync(host, token, Body("growth", "monthly"));

        Assert.Equal(HttpStatusCode.Accepted, status);
        await using var context = db.CreateContext();
        var entry = await context.AuditLogs.AsNoTracking().SingleAsync(
            a => a.Action == nameof(ChangePlanCommand) && a.TargetId == account.PublicId);
        Assert.True(entry.Succeeded);
    }

    // FR-BI-15: Moneta charges a bigger plan at once and moves a smaller one to the renewal; the answer says both.
    [FunctionalFact]
    public async Task GivenSubscription_WhenPlanChanges_ThenAcceptedWithTheNewMessage()
    {
        var fake = new FakeBillingProvider();
        using var host = StartHost(fake);
        var (_, token) = await SubscriberAsync();

        var (status, body) = await PutAsync(host, token, Body("growth", "monthly"));

        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Contains(
            "Your plan change was sent: a change that costs more shows on your account once its payment is confirmed, and one that costs less from your next renewal.",
            Messages(body));
        Assert.False(string.IsNullOrWhiteSpace(Assert.Single(fake.IdempotencyKeys)));
    }
}
