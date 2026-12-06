using ArturRios.Heimdall.Billing.Paddle;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.Extensions.DependencyInjection;

namespace ArturRios.Heimdall.WebApi.Tests.Billing.Paddle;

// The host registers the provider HEIMDALL_BILLING_PROVIDER names, and starting it reaches nothing: the host runs
// in-memory and no Paddle address is resolvable from a test.
[Collection(nameof(FunctionalCollection))]
public class PaddleRegistrationTests(PostgresFixture db)
{
    private static WebApiHostOptions Options(Dictionary<string, string?> settings)
    {
        var options = new WebApiHostOptions { EnvironmentName = "local" };

        foreach (var setting in settings)
        {
            options.Configuration[setting.Key] = setting.Value;
        }

        return options;
    }

    [FunctionalFact]
    public void GivenPaddleSettings_WhenTheHostStarts_ThenThePaddleProviderIsRegistered()
    {
        _ = db;
        using var host = WebApiHost<Program>.Start(Options(new Dictionary<string, string?>
        {
            [BillingOptions.ProviderVariable] = "paddle",
            [PaddleOptions.EnvironmentVariable] = "sandbox",
            [PaddleOptions.ApiKeyVariable] = "pdl_sdbx_apikey_placeholder",
            [PaddleOptions.WebhookSecretVariable] = "pdl_ntfset_placeholder",
            [PaddleOptions.CheckoutUrlVariable] = "https://checkout.example.com/checkout",
            [PaddleOptions.PriceIdsVariable] =
                "starter:pri_01m93kr2f9hezakmfxhg8d805s:pri_01m93kr2pqdtxcs64knwfqqjgb,"
                + "growth:pri_01m93kr35fyn7ernhgrqr2fm5n:pri_01m93kr3c64ffsbq77j3h2vcyq,"
                + "scale:pri_01m93kr3tq0z39y4nabk80b7dv:pri_01m93kr41az3cchezhrbberwwq"
        }));

        var provider = host.Services.GetRequiredService<IBillingProvider>();

        Assert.Equal("paddle", provider.Name);
        Assert.True(host.Services.GetRequiredService<BillingOptions>().Enabled);
        Assert.Equal(
            "https://sandbox-api.paddle.com/",
            host.Services.GetRequiredService<PaddleClient>().BaseAddress?.ToString());
    }

    [FunctionalFact]
    public void GivenNoProvider_WhenTheHostStarts_ThenTheNullProviderIsRegistered()
    {
        _ = db;
        using var host = WebApiHost<Program>.Start(Options([]));

        Assert.IsType<NullBillingProvider>(host.Services.GetRequiredService<IBillingProvider>());
    }
}
