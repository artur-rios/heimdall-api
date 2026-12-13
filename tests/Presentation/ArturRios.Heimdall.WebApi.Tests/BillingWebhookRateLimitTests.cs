using System.Net;
using System.Text;
using System.Text.Json;
using ArturRios.Configuration.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Registration;
using ArturRios.Heimdall.WebApi.Security;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for the rate limit on POST /api/billing/{provider}/webhook (Threat Model TH-60). The route is
// anonymous and every refusal writes an audit row, so one address is held to a minute's budget. The fixture leaves
// billing off, so each request is refused with 503: the limiter counts a request before the handler runs, whatever it
// answers. A trusted caller's named address gives each test a bucket of its own.
[Collection(nameof(FunctionalCollection))]
public class BillingWebhookRateLimitTests() : WebApiTest<Program>(EnvironmentType.Local)
{
    private const string Route = "/api/billing/any/webhook";

    private async Task<HttpResponseMessage> PostAsync(string clientAddress)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Route)
        {
            Content = new StringContent("""{"any":"body"}""", Encoding.UTF8, "application/json")
        };

        request.Headers.Add(AuthRateLimitPartition.CallerKeyHeader, PostgresFixture.TrustedCallerKey);
        request.Headers.Add(AuthRateLimitPartition.ClientAddressHeader, clientAddress);

        return await Gateway.Client.SendAsync(request);
    }

    [FunctionalFact]
    public async Task GivenOneAddressSpentTheMinutesBudget_WhenItPostsAgain_ThenTooManyRequestsAndAnotherAddressIsServed()
    {
        // Given an address that posted the minute's budget
        for (var attempt = 1; attempt <= RateLimitingConfiguration.BillingWebhookPermitLimit; attempt++)
        {
            using var allowed = await PostAsync("203.0.113.90");
            Assert.NotEqual(HttpStatusCode.TooManyRequests, allowed.StatusCode);
        }

        // When it posts once more, and another address posts
        using var limited = await PostAsync("203.0.113.90");
        using var other = await PostAsync("203.0.113.91");

        // Then
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
        using var document = JsonDocument.Parse(await limited.Content.ReadAsStringAsync());
        Assert.Equal(
            RateLimitMessages.TooManyRequests,
            document.RootElement.GetProperty("errors").EnumerateArray().First().GetString());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, other.StatusCode);
    }
}
