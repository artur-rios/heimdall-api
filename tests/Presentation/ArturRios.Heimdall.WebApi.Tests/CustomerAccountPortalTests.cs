using System.Net;
using System.Net.Http.Headers;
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

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for POST /api/customer-account/portal (UC-78, FR-BI-16): a Scope Admin whose account has a
// customer at the provider is sent to the provider's portal. Nothing is written but the audit entry, and the
// portal's address (a session credential) is never stored. No test reaches a provider.
[Collection(nameof(FunctionalCollection))]
public class CustomerAccountPortalTests(PostgresFixture db)
{
    private const string Route = "/api/customer-account/portal";
    private const string PortalUrl = "https://portal.test/session/secret-credential";

    private static WebApiHost<Program> StartHost(FakeBillingProvider fake, bool billingOn = true)
    {
        var options = new WebApiHostOptions
        {
            EnvironmentName = "local",
            ConfigureServices = services => services.AddSingleton<IBillingProvider>(fake)
        };

        return WebApiHost<Program>.Start(billingOn ? options.Enable() : options);
    }

    private static FakeBillingProvider Fake() =>
        new() { PortalResult = BillingResult<Uri>.Ok(new Uri(PortalUrl)) };

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(WebApiHost<Program> host, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Route);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await host.Client.SendAsync(request);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        return (response.StatusCode, document.RootElement.Clone());
    }

    private static string[] Errors(JsonElement body) =>
        [.. body.GetProperty("errors").EnumerateArray().Select(x => x.GetString()!)];

    private async Task<(CustomerAccount Account, string Token)> HolderAsync(
        string? customerId, string? subscriptionId, CustomerAccountStatuses status = CustomerAccountStatuses.Active,
        string provider = BillingOptions.FakeProvider)
    {
        var account = await CustomerSeeds.AccountAsync(db, Plan.StarterId, status);
        var holder = await CustomerSeeds.HolderAsync(db, account);
        await using var context = db.CreateContext();
        context.Attach(account);
        account.BillingCustomerId = customerId;
        account.BillingSubscriptionId = subscriptionId is null ? null : $"{subscriptionId}_{Guid.NewGuid():N}";
        account.BillingProvider = provider;
        await context.SaveChangesAsync();

        return (account, TestTokens.For(holder.PublicId, (int)Roles.ScopeAdmin));
    }

    [FunctionalFact]
    public async Task GivenABillingCustomerWithASubscription_WhenOpeningThePortal_ThenTheUrlIsAnsweredAndTheSubscriptionSent()
    {
        var fake = Fake();
        using var host = StartHost(fake);
        var (account, token) = await HolderAsync("ctm_mine", "sub_mine");

        var (status, body) = await PostAsync(host, token);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = body.GetProperty("data");
        Assert.Equal(PortalUrl, data.GetProperty("url").GetString());
        Assert.Equal(account.PublicId, data.GetProperty("id").GetGuid());
        Assert.Equal(("ctm_mine", account.BillingSubscriptionId), Assert.Single(fake.PortalSessions));
    }

    [FunctionalFact]
    public async Task GivenABillingCustomerWithoutSubscription_WhenOpeningThePortal_ThenNoSubscriptionIsSent()
    {
        var fake = Fake();
        using var host = StartHost(fake);
        var (_, token) = await HolderAsync("ctm_mine", null, CustomerAccountStatuses.NoPlan);

        var (status, _) = await PostAsync(host, token);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(("ctm_mine", (string?)null), Assert.Single(fake.PortalSessions));
    }

    [FunctionalTheory]
    [InlineData(CustomerAccountStatuses.PastDue)]
    [InlineData(CustomerAccountStatuses.Suspended)]
    public async Task GivenAnAccountThatCannotWork_WhenOpeningThePortal_Then200(CustomerAccountStatuses accountStatus)
    {
        var fake = Fake();
        using var host = StartHost(fake);
        var (_, token) = await HolderAsync("ctm_mine", "sub_mine", accountStatus);

        var (status, _) = await PostAsync(host, token);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Single(fake.PortalSessions);
    }

    [FunctionalFact]
    public async Task GivenACustomerAProviderNoLongerConfiguredGave_WhenOpeningThePortal_Then409NoBillingCustomer()
    {
        // Given a customer and a subscription the previous provider gave: the configured one has no portal for them
        var fake = Fake();
        using var host = StartHost(fake);
        var (_, token) = await HolderAsync("ctm_retired", "sub_retired", provider: "retired");

        // When
        var (status, body) = await PostAsync(host, token);

        // Then
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal([CustomerAccountMessages.NoBillingCustomer], Errors(body));
        Assert.Empty(fake.PortalSessions);
    }

    [FunctionalFact]
    public async Task GivenNoBillingCustomer_WhenOpeningThePortal_Then409NoBillingCustomer()
    {
        var fake = Fake();
        using var host = StartHost(fake);
        var (_, token) = await HolderAsync(null, null, CustomerAccountStatuses.NoPlan);

        var (status, body) = await PostAsync(host, token);

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal([CustomerAccountMessages.NoBillingCustomer], Errors(body));
        Assert.Empty(fake.PortalSessions);
    }

    [FunctionalFact]
    public async Task GivenAScopeAdminWithoutAnAccount_WhenOpeningThePortal_Then404NoCustomerAccount()
    {
        var fake = Fake();
        using var host = StartHost(fake);
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin);

        var (status, body) = await PostAsync(host, TestTokens.For(person.PublicId, (int)Roles.ScopeAdmin));

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal([CustomerAccountMessages.NoCustomerAccount], Errors(body));
        Assert.Empty(fake.PortalSessions);
    }

    [FunctionalFact]
    public async Task GivenTheProviderUnavailable_WhenOpeningThePortal_Then503()
    {
        var fake = new FakeBillingProvider { PortalResult = BillingResult<Uri>.Unavailable() };
        using var host = StartHost(fake);
        var (_, token) = await HolderAsync("ctm_mine", "sub_mine");

        var (status, body) = await PostAsync(host, token);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal([CustomerAccountMessages.BillingUnavailable], Errors(body));
        Assert.Single(fake.PortalSessions);
    }

    [FunctionalFact]
    public async Task GivenTheProviderRejects_WhenOpeningThePortal_Then503()
    {
        var fake = new FakeBillingProvider { PortalResult = BillingResult<Uri>.Rejected("customer_not_found") };
        using var host = StartHost(fake);
        var (_, token) = await HolderAsync("ctm_mine", "sub_mine");

        var (status, body) = await PostAsync(host, token);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal([CustomerAccountMessages.BillingUnavailable], Errors(body));
    }

    [FunctionalFact]
    public async Task GivenBillingOff_WhenOpeningThePortal_Then503()
    {
        var fake = Fake();
        using var host = StartHost(fake, billingOn: false);
        var (_, token) = await HolderAsync("ctm_mine", "sub_mine");

        var (status, body) = await PostAsync(host, token);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal([CustomerAccountMessages.BillingUnavailable], Errors(body));
        Assert.Empty(fake.PortalSessions);
    }

    [FunctionalFact]
    public async Task GivenAUser_WhenOpeningThePortal_Then403()
    {
        var fake = Fake();
        using var host = StartHost(fake);
        var person = await Seeds.PersonAsync(db, Roles.User);

        var (status, _) = await PostAsync(host, TestTokens.For(person.PublicId, (int)Roles.User));

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Empty(fake.PortalSessions);
    }

    [FunctionalFact]
    public async Task GivenAnOpenedPortal_WhenAudited_ThenTheEntryTargetsTheAccountAndHoldsNoUrl()
    {
        var fake = Fake();
        using var host = StartHost(fake);
        var (account, token) = await HolderAsync("ctm_mine", "sub_mine");

        var (status, _) = await PostAsync(host, token);

        Assert.Equal(HttpStatusCode.OK, status);
        await using var context = db.CreateContext();
        var entry = await context.AuditLogs.AsNoTracking().SingleAsync(
            a => a.Action == nameof(OpenBillingPortalCommand) && a.TargetId == account.PublicId);
        Assert.True(entry.Succeeded);
        Assert.DoesNotContain("secret-credential", JsonSerializer.Serialize(entry));
    }
}
