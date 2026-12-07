using ArturRios.Heimdall.Billing.Paddle;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.WebApi.Tests.Billing.Paddle;

// Unit tests for the Paddle settings (rulings 2 to 4), read the way the host reads them.
public class PaddleOptionsTests
{
    private const string PriceIds =
        "starter:pri_01m93kr2f9hezakmfxhg8d805s:pri_01m93kr2pqdtxcs64knwfqqjgb,"
        + "growth:pri_01m93kr35fyn7ernhgrqr2fm5n:pri_01m93kr3c64ffsbq77j3h2vcyq,"
        + "scale:pri_01m93kr3tq0z39y4nabk80b7dv:pri_01m93kr41az3cchezhrbberwwq";

    private static Dictionary<string, string> Settings() => new()
    {
        ["HEIMDALL_PADDLE_ENVIRONMENT"] = "sandbox",
        ["HEIMDALL_PADDLE_API_KEY"] = "pdl_sdbx_apikey_placeholder",
        ["HEIMDALL_PADDLE_WEBHOOK_SECRET"] = "pdl_ntfset_placeholder",
        ["HEIMDALL_PADDLE_PRICE_IDS"] = PriceIds,
        ["HEIMDALL_PADDLE_CHECKOUT_URL"] = "https://checkout.example.com/checkout"
    };

    private static PaddleOptions Read(Dictionary<string, string> settings) =>
        PaddleOptions.From(key => settings.GetValueOrDefault(key));

    [UnitFact]
    public void GivenEverySetting_WhenRead_ThenTheyAreParsed()
    {
        // When
        var options = Read(Settings());

        // Then
        Assert.Equal(PaddleEnvironments.Sandbox, options.Environment);
        Assert.Equal("pdl_sdbx_apikey_placeholder", options.ApiKey);
        Assert.Equal("pdl_ntfset_placeholder", options.WebhookSecret);
        Assert.Equal("https://checkout.example.com/checkout", options.CheckoutUrl);
        Assert.Equal(3, options.PriceIds.Count);
        Assert.Equal("pri_01m93kr3c64ffsbq77j3h2vcyq", options.PriceIdFor("growth", BillingCycles.Yearly));
        Assert.Equal("pri_01m93kr2f9hezakmfxhg8d805s", options.PriceIdFor("starter", BillingCycles.Monthly));
        Assert.Equal(("scale", BillingCycles.Monthly), options.PlanFor("pri_01m93kr3tq0z39y4nabk80b7dv"));
        Assert.Equal(("starter", BillingCycles.Yearly), options.PlanFor("pri_01m93kr2pqdtxcs64knwfqqjgb"));
        Assert.Null(options.PlanFor("pri_unknown"));
    }

    [UnitFact]
    public void GivenSomeSettingsMissing_WhenRead_ThenItThrowsNamingThem()
    {
        // Given
        var settings = Settings();
        settings.Remove("HEIMDALL_PADDLE_API_KEY");
        settings.Remove("HEIMDALL_PADDLE_CHECKOUT_URL");

        // When
        var exception = Assert.Throws<InvalidOperationException>(() => Read(settings));

        // Then
        Assert.Contains("HEIMDALL_PADDLE_API_KEY", exception.Message);
        Assert.Contains("HEIMDALL_PADDLE_CHECKOUT_URL", exception.Message);
        Assert.DoesNotContain("HEIMDALL_PADDLE_WEBHOOK_SECRET", exception.Message);
    }

    [UnitFact]
    public void GivenAPlanCodeMissingFromPriceIds_WhenRead_ThenItThrows()
    {
        // Given
        var settings = Settings();
        settings["HEIMDALL_PADDLE_PRICE_IDS"] =
            "starter:pri_01m93kr2f9hezakmfxhg8d805s:pri_01m93kr2pqdtxcs64knwfqqjgb";

        // When
        var exception = Assert.Throws<InvalidOperationException>(() => Read(settings));

        // Then
        Assert.Contains("HEIMDALL_PADDLE_PRICE_IDS", exception.Message);
        Assert.Contains("growth", exception.Message);
    }

    [UnitTheory]
    [InlineData("starter:pri_same:pri_same,growth:pri_g1:pri_g2,scale:pri_s1:pri_s2")]
    [InlineData("starter:pri_s1:pri_s2,growth:pri_s1:pri_g2,scale:pri_c1:pri_c2")]
    public void GivenARepeatedPriceId_WhenRead_ThenItThrows(string priceIds)
    {
        // Given — one price id for two plans or cycles: no event naming it could be told apart
        var settings = Settings();
        settings["HEIMDALL_PADDLE_PRICE_IDS"] = priceIds;

        // When
        var exception = Assert.Throws<InvalidOperationException>(() => Read(settings));

        // Then — at start-up, naming the variable and the id
        Assert.Contains("HEIMDALL_PADDLE_PRICE_IDS", exception.Message);
        Assert.Contains(priceIds.StartsWith("starter:pri_same", StringComparison.Ordinal) ? "pri_same" : "pri_s1", exception.Message);
    }

    [UnitFact]
    public void GivenAnUnknownPlanCode_WhenRead_ThenItThrows()
    {
        // Given
        var settings = Settings();
        settings["HEIMDALL_PADDLE_PRICE_IDS"] = PriceIds + ",platinum:pri_a:pri_b";

        // When
        var exception = Assert.Throws<InvalidOperationException>(() => Read(settings));

        // Then
        Assert.Contains("platinum", exception.Message);
    }

    [UnitFact]
    public void GivenALiveKeyInSandbox_WhenRead_ThenItThrows()
    {
        // Given
        var settings = Settings();
        settings["HEIMDALL_PADDLE_API_KEY"] = "pdl_live_apikey_placeholder";

        // When
        var exception = Assert.Throws<InvalidOperationException>(() => Read(settings));

        // Then
        Assert.Contains("HEIMDALL_PADDLE_API_KEY", exception.Message);
        Assert.DoesNotContain("pdl_live_apikey_placeholder", exception.Message);
    }

    [UnitFact]
    public void GivenASandboxKeyInProduction_WhenRead_ThenItThrows()
    {
        // Given
        var settings = Settings();
        settings["HEIMDALL_PADDLE_ENVIRONMENT"] = "production";

        // Then
        Assert.Throws<InvalidOperationException>(() => Read(settings));
    }

    [UnitFact]
    public void GivenAnUnknownEnvironment_WhenRead_ThenItThrows()
    {
        // Given
        var settings = Settings();
        settings["HEIMDALL_PADDLE_ENVIRONMENT"] = "staging";

        // Then
        Assert.Throws<InvalidOperationException>(() => Read(settings));
    }

    [UnitTheory]
    [InlineData("http://checkout.example.com/checkout", true)]
    [InlineData("http://localhost:8081/checkout", false)]
    [InlineData("http://127.0.0.1:8081/checkout", false)]
    [InlineData("https://checkout.example.com/checkout", false)]
    [InlineData("not a url", true)]
    public void GivenAnHttpCheckoutUrlNotOnLocalhost_WhenRead_ThenItThrows(string url, bool throws)
    {
        // Given
        var settings = Settings();
        settings["HEIMDALL_PADDLE_CHECKOUT_URL"] = url;

        // Then
        if (throws)
        {
            var exception = Assert.Throws<InvalidOperationException>(() => Read(settings));
            Assert.Contains("HEIMDALL_PADDLE_CHECKOUT_URL", exception.Message);
        }
        else
        {
            Assert.Equal(url, Read(settings).CheckoutUrl);
        }
    }
}
