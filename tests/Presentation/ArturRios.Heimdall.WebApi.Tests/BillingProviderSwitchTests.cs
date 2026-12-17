using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Billing;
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

// Functional tests for what is left behind when the payment provider is replaced (FR-BI-18, FR-BI-19): an account's
// billing ids are stored with the provider that gave them, and ids a provider no longer configured gave mean nothing to
// the configured one. Such a subscription can't be canceled through Heimdall any more, so it neither shows the account
// as subscribed nor blocks its holder's deletion; the operator cancels it at the old provider. The host runs with
// billing on and FakeBillingProvider ("fake").
[Collection(nameof(FunctionalCollection))]
public class BillingProviderSwitchTests(PostgresFixture db)
{
    private static WebApiHost<Program> StartHost() =>
        WebApiHost<Program>.Start(new WebApiHostOptions
        {
            EnvironmentName = "local",
            ConfigureServices = services => services.AddSingleton<IBillingProvider>(new FakeBillingProvider())
        }.Enable());

    private static async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(
        WebApiHost<Program> host, HttpMethod method, string route, string token)
    {
        using var request = new HttpRequestMessage(method, route);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await host.Client.SendAsync(request);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        return (response.StatusCode, document.RootElement.Clone());
    }

    private async Task<(CustomerAccount Account, Person Holder)> SubscriberAsync(string provider)
    {
        var account = await CustomerSeeds.AccountAsync(db, Plan.StarterId);
        var holder = await CustomerSeeds.HolderAsync(db, account);
        await using var context = db.CreateContext();
        await context.CustomerAccounts.Where(x => x.Id == account.Id)
            .ExecuteUpdateAsync(x => x
                .SetProperty(a => a.BillingSubscriptionId, $"sub_{Guid.NewGuid():N}")
                .SetProperty(a => a.BillingCustomerId, "ctm_switch")
                .SetProperty(a => a.BillingProvider, provider));

        return (account, holder);
    }

    [FunctionalTheory]
    [InlineData("fake", true)]
    [InlineData("retired", false)]
    public async Task GivenASubscription_WhenTheDeletionImpactIsRead_ThenOnlyTheConfiguredProvidersBlocks(
        string provider, bool blocks)
    {
        // Given
        var (_, holder) = await SubscriberAsync(provider);
        using var host = StartHost();

        // When
        var (status, body) = await SendAsync(
            host, HttpMethod.Get, "/api/persons/me/deletion-impact", TestTokens.For(holder.PublicId, (int)Roles.ScopeAdmin));

        // Then
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(blocks, body.GetProperty("data").GetProperty("subscriptionBlocks").GetBoolean());
    }

    [FunctionalTheory]
    [InlineData("fake", HttpStatusCode.Conflict)]
    [InlineData("retired", HttpStatusCode.OK)]
    public async Task GivenASubscription_WhenASystemAdminDeletesTheHolder_ThenOnlyTheConfiguredProvidersRefuses(
        string provider, HttpStatusCode expected)
    {
        // Given
        var (_, holder) = await SubscriberAsync(provider);
        using var host = StartHost();

        // When
        var (status, body) = await SendAsync(
            host, HttpMethod.Delete, $"/api/persons/{holder.PublicId}", TestTokens.ForRole((int)Roles.SystemAdmin));

        // Then
        Assert.Equal(expected, status);
        await using var context = db.CreateContext();
        var deleted = await context.Persons.AsNoTracking().Where(x => x.Id == holder.Id).Select(x => x.IsDeleted).SingleAsync();
        Assert.Equal(expected == HttpStatusCode.OK, deleted);

        if (expected == HttpStatusCode.Conflict)
        {
            Assert.Contains(
                CustomerAccountMessages.SubscriptionBlocksDeletion,
                body.GetProperty("errors").EnumerateArray().Select(x => x.GetString()));
        }
    }

    // AF-80g (ruling AC): only a subscription at the configured provider refuses a free grant; one a retired provider
    // holds is granted over, its id kept for the operator, who cancels it there.
    [FunctionalTheory]
    [InlineData("fake", HttpStatusCode.Conflict)]
    [InlineData("retired", HttpStatusCode.OK)]
    public async Task GivenASubscription_WhenASystemAdminGrantsAFreePlan_ThenOnlyTheConfiguredProvidersRefuses(
        string provider, HttpStatusCode expected)
    {
        // Given
        var (account, _) = await SubscriberAsync(provider);
        string subscription;
        await using (var context = db.CreateContext())
        {
            subscription = (await context.CustomerAccounts.AsNoTracking().SingleAsync(x => x.Id == account.Id))
                .BillingSubscriptionId!;
        }

        using var host = StartHost();
        using var request = new HttpRequestMessage(
            HttpMethod.Put, $"/api/customer-accounts/{account.PublicId}/complimentary")
        {
            Content = JsonContent.Create(new { plan = "scale" })
        };
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await host.Client.SendAsync(request);

        // Then — refused or granted, the subscription's id stays
        Assert.Equal(expected, response.StatusCode);
        await using var check = db.CreateContext();
        var stored = await check.CustomerAccounts.AsNoTracking().SingleAsync(x => x.Id == account.Id);
        Assert.Equal(subscription, stored.BillingSubscriptionId);
        Assert.Equal(provider, stored.BillingProvider);

        if (expected == HttpStatusCode.Conflict)
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Contains(
                CustomerAccountMessages.HasLiveSubscription,
                document.RootElement.GetProperty("errors").EnumerateArray().Select(x => x.GetString()));
            Assert.Equal(Plan.StarterId, stored.PlanId);
            Assert.False(stored.IsComplimentary);
        }
        else
        {
            Assert.Equal(Plan.ScaleId, stored.PlanId);
            Assert.True(stored.IsComplimentary);
        }
    }

    [FunctionalTheory]
    [InlineData("fake", true)]
    [InlineData("retired", false)]
    public async Task GivenASubscription_WhenTheAccountIsRead_ThenOnlyTheConfiguredProvidersIsSubscribed(
        string provider, bool subscribed)
    {
        // Given
        var (_, holder) = await SubscriberAsync(provider);
        using var host = StartHost();

        // When
        var (status, body) = await SendAsync(
            host, HttpMethod.Get, "/api/customer-account", TestTokens.For(holder.PublicId, (int)Roles.ScopeAdmin));

        // Then — a retired provider's subscription is none here, so the customer is offered a checkout
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(subscribed, body.GetProperty("data").GetProperty("subscribed").GetBoolean());
    }
}
