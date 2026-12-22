using ArturRios.Billing;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.WebApi.Registration;
using ArturRios.Heimdall.WebApi.Tests.Support.Moneta;
using ArturRios.Util.Test.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace ArturRios.Heimdall.WebApi.Tests;

// Unit tests for choosing the payment provider (FR-BI-19): HEIMDALL_BILLING_PROVIDER=moneta registers Moneta's package
// from the HEIMDALL_MONETA_* settings, which must name a price for every plan; anything else but blank or the test
// provider fails the start-up.
public class MonetaRegistrationTests
{
    private static Dictionary<string, string?> MonetaSettings(string priceIds = MonetaPayloads.PriceIds) => new()
    {
        [BillingOptions.ProviderVariable] = "moneta",
        ["HEIMDALL_MONETA_BASE_URL"] = "https://moneta-api-hml.techcraftsmen.net",
        ["HEIMDALL_MONETA_API_KEY"] = "mk_test",
        ["HEIMDALL_MONETA_WEBHOOK_SECRET"] = MonetaPayloads.Secret,
        ["HEIMDALL_MONETA_PRICE_IDS"] = priceIds,
        ["HEIMDALL_MONETA_SUCCESS_URL"] = "https://heimdall-hml.techcraftsmen.net/billing?checkout=completed",
        ["HEIMDALL_MONETA_CANCEL_URL"] = "https://heimdall-hml.techcraftsmen.net/billing",
        ["HEIMDALL_MONETA_RETURN_URL"] = "https://heimdall-hml.techcraftsmen.net/billing"
    };

    private static IBillingProvider Register(Dictionary<string, string?> settings, string environment = "Production")
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddBilling(configuration, new TestEnvironment(environment));

        return services.BuildServiceProvider().GetRequiredService<IBillingProvider>();
    }

    [UnitFact]
    public void GivenMonetaProviderWithAllSettings_WhenAppStarts_ThenProviderIsMoneta()
    {
        Assert.Equal("moneta", Register(MonetaSettings()).Name);
    }

    [UnitFact]
    public void GivenMonetaProviderWithoutPriceIds_WhenAppStarts_ThenStartupFailsNamingTheSetting()
    {
        var settings = MonetaSettings();
        settings.Remove("HEIMDALL_MONETA_PRICE_IDS");

        var error = Assert.Throws<InvalidOperationException>(() => Register(settings));

        Assert.Contains("HEIMDALL_MONETA_PRICE_IDS", error.Message);
    }

    // Heimdall opens only Moneta's hosted checkout, which needs both addresses: without one every checkout would be
    // refused, so it fails the start-up instead (FR-BI-19).
    [UnitTheory]
    [InlineData("HEIMDALL_MONETA_SUCCESS_URL", null)]
    [InlineData("HEIMDALL_MONETA_SUCCESS_URL", " ")]
    [InlineData("HEIMDALL_MONETA_CANCEL_URL", null)]
    [InlineData("HEIMDALL_MONETA_CANCEL_URL", "")]
    public void GivenMonetaProviderWithoutACheckoutAddress_WhenAppStarts_ThenStartupFailsNamingTheSetting(
        string setting, string? value)
    {
        var settings = MonetaSettings();
        settings[setting] = value;

        var error = Assert.Throws<InvalidOperationException>(() => Register(settings));

        Assert.Contains(setting, error.Message);
    }

    [UnitFact]
    public void GivenMonetaProviderWithoutAReturnAddress_WhenAppStarts_ThenProviderIsMoneta()
    {
        var settings = MonetaSettings();
        settings.Remove("HEIMDALL_MONETA_RETURN_URL");

        Assert.Equal("moneta", Register(settings).Name);
    }

    [UnitFact]
    public void GivenPriceIdsMissingAPlan_WhenAppStarts_ThenStartupFails()
    {
        var settings = MonetaSettings("starter:price_starter_m:price_starter_y,growth:price_growth_m:price_growth_y");

        var error = Assert.Throws<InvalidOperationException>(() => Register(settings));

        Assert.Contains("HEIMDALL_MONETA_PRICE_IDS", error.Message);
        Assert.Contains("'scale'", error.Message);
    }

    [UnitFact]
    public void GivenPaddleProvider_WhenAppStarts_ThenStartupFailsNamingTheProviderVariable()
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => Register(new Dictionary<string, string?> { [BillingOptions.ProviderVariable] = "paddle" }));

        Assert.Contains(BillingOptions.ProviderVariable, error.Message);
        Assert.Contains("moneta", error.Message);
    }

    [UnitFact]
    public void GivenNoProvider_WhenAppStarts_ThenBillingIsOff()
    {
        Assert.Equal("none", Register([]).Name);
    }

    // The test helpers speak Moneta's wire format: the registered provider reads their event, signature and proof.
    [UnitFact]
    public void GivenASignedSubscriptionEvent_WhenMonetaReadsIt_ThenTheReferenceIsVerified()
    {
        var provider = Register(MonetaSettings());
        var account = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow;
        var body = MonetaPayloads.Subscription("subscription.updated", "Active", "sub_1", "price_growth_y", account, now,
            "evt_1");

        var reading = provider.ReadWebhook(MonetaSigner.Sign(body, MonetaPayloads.Secret, now, "evt_1"), body, now);

        var subscription = Assert.IsType<WebhookReading.Event>(reading).BillingEvent.Subscription!;
        Assert.Equal(account, subscription.Reference);
        Assert.Equal("growth", subscription.PlanCode);
        Assert.Equal(BillingCycles.Yearly, subscription.Cycle);
        Assert.Equal(SubscriptionStates.Active, subscription.State);
    }

    [UnitFact]
    public void GivenAReferenceProvedWithAnotherSecret_WhenMonetaReadsIt_ThenItHasNoReference()
    {
        var provider = Register(MonetaSettings());
        var now = DateTimeOffset.UtcNow;
        var body = MonetaPayloads.Subscription("subscription.updated", "Active", "sub_1", "price_growth_y",
            Guid.NewGuid().ToString(), now, "evt_2", proofSecret: "whsec_b3RoZXItYXBwLXNlY3JldA==");

        var reading = provider.ReadWebhook(MonetaSigner.Sign(body, MonetaPayloads.Secret, now, "evt_2"), body, now);

        Assert.Null(Assert.IsType<WebhookReading.Event>(reading).BillingEvent.Subscription!.Reference);
    }

    private sealed class TestEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "ArturRios.Heimdall.WebApi";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
