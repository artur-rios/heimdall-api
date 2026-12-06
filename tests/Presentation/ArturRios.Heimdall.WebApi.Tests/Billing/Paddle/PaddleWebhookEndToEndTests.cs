using System.Net;
using System.Text;
using ArturRios.Heimdall.Billing.Paddle;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.WebApi.Tests.Billing.Paddle.Support;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.WebApi.Tests.Billing.Paddle;

// UC-79 end to end with Paddle: real signed Paddle bodies posted to /api/billing/paddle/webhook, read by the Paddle
// provider the host registers from its settings. Nothing on this path calls Paddle.
[Collection(nameof(FunctionalCollection))]
public class PaddleWebhookEndToEndTests(PostgresFixture db)
{
    private const string Route = "/api/billing/paddle/webhook";

    private static WebApiHost<Program> StartHost()
    {
        var options = new WebApiHostOptions { EnvironmentName = "local" };
        var settings = new Dictionary<string, string?>
        {
            [BillingOptions.ProviderVariable] = "paddle",
            [PaddleOptions.EnvironmentVariable] = "sandbox",
            [PaddleOptions.ApiKeyVariable] = "pdl_sdbx_apikey_placeholder",
            [PaddleOptions.WebhookSecretVariable] = PaddleEvents.Secret,
            [PaddleOptions.CheckoutUrlVariable] = "https://checkout.example.com/checkout",
            [PaddleOptions.PriceIdsVariable] =
                $"starter:{PaddleEvents.StarterMonthly}:pri_01m93kr2pqdtxcs64knwfqqjgb,"
                + "growth:pri_01m93kr35fyn7ernhgrqr2fm5n:" + PaddleEvents.GrowthYearly + ","
                + "scale:pri_01m93kr3tq0z39y4nabk80b7dv:pri_01m93kr41az3cchezhrbberwwq"
        };

        foreach (var setting in settings)
        {
            options.Configuration[setting.Key] = setting.Value;
        }

        return WebApiHost<Program>.Start(options);
    }

    private static async Task<HttpStatusCode> PostAsync(WebApiHost<Program> host, string body, string signature)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Route)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("Paddle-Signature", signature);

        return (await host.Client.SendAsync(request)).StatusCode;
    }

    [FunctionalFact]
    public async Task GivenASignedPaddleActivation_WhenPosted_ThenTheAccountIsActive()
    {
        var account = await CustomerSeeds.AccountAsync(db, null, CustomerAccountStatuses.NoPlan);
        var subscription = $"sub_{Guid.NewGuid():N}";
        var eventId = $"evt_{Guid.NewGuid():N}";
        var body = PaddleEvents.Subscription(
            eventType: "subscription.activated", subscriptionId: subscription, accountId: account.PublicId,
            eventId: eventId);
        using var host = StartHost();

        var status = await PostAsync(host, body, PaddleEvents.Sign(body, PaddleEvents.Secret, DateTimeOffset.UtcNow));

        Assert.Equal(HttpStatusCode.OK, status);
        await using var context = db.CreateContext();
        var stored = await context.CustomerAccounts.AsNoTracking().SingleAsync(x => x.Id == account.Id);
        Assert.Equal(CustomerAccountStatuses.Active, stored.Status);
        Assert.Equal(Plan.GrowthId, stored.PlanId);
        Assert.Equal(BillingCycles.Yearly, stored.BillingCycle);
        Assert.Equal(subscription, stored.BillingSubscriptionId);
        Assert.Equal("ctm_01test", stored.BillingCustomerId);
        var recorded = await context.BillingEvents.AsNoTracking().SingleAsync(x => x.ProviderEventId == eventId);
        Assert.Equal("paddle", recorded.Provider);
        Assert.Equal("subscription.activated", recorded.EventType);
        Assert.True(recorded.Applied);
    }

    [FunctionalFact]
    public async Task GivenASignedActivationNamingAnAccountWithoutItsProof_WhenPosted_ThenTheAccountIsUnchanged()
    {
        // Given — a stranger's own checkout, its custom data naming a victim's account without the proof Heimdall's
        // checkout carries
        var victim = await CustomerSeeds.AccountAsync(db, null, CustomerAccountStatuses.NoPlan);
        var subscription = $"sub_{Guid.NewGuid():N}";
        var eventId = $"evt_{Guid.NewGuid():N}";
        var body = PaddleEvents.Subscription(
            eventType: "subscription.activated", subscriptionId: subscription, accountId: victim.PublicId,
            eventId: eventId, withProof: false);
        using var host = StartHost();

        // When
        var status = await PostAsync(host, body, PaddleEvents.Sign(body, PaddleEvents.Secret, DateTimeOffset.UtcNow));

        // Then — answered and recorded against no account, and the victim's account is untouched
        Assert.Equal(HttpStatusCode.OK, status);
        await using var context = db.CreateContext();
        var stored = await context.CustomerAccounts.AsNoTracking().SingleAsync(x => x.Id == victim.Id);
        Assert.Equal(CustomerAccountStatuses.NoPlan, stored.Status);
        Assert.Null(stored.BillingSubscriptionId);
        Assert.Null(stored.BillingCustomerId);
        var recorded = await context.BillingEvents.AsNoTracking().SingleAsync(x => x.ProviderEventId == eventId);
        Assert.Null(recorded.CustomerAccountId);
        Assert.False(recorded.Applied);
    }

    [FunctionalFact]
    public async Task GivenATamperedPaddleBody_WhenPosted_Then401()
    {
        var account = await CustomerSeeds.AccountAsync(db, null, CustomerAccountStatuses.NoPlan);
        var eventId = $"evt_{Guid.NewGuid():N}";
        var signed = PaddleEvents.Subscription(accountId: account.PublicId, eventId: eventId, priceId: PaddleEvents.StarterMonthly);
        var tampered = PaddleEvents.Subscription(accountId: account.PublicId, eventId: eventId);
        using var host = StartHost();

        var status = await PostAsync(host, tampered, PaddleEvents.Sign(signed, PaddleEvents.Secret, DateTimeOffset.UtcNow));

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        await using var context = db.CreateContext();
        Assert.False(await context.BillingEvents.AnyAsync(x => x.ProviderEventId == eventId));
        Assert.Equal(CustomerAccountStatuses.NoPlan,
            (await context.CustomerAccounts.AsNoTracking().SingleAsync(x => x.Id == account.Id)).Status);
    }
}
