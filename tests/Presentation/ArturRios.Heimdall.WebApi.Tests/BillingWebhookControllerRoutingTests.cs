using System.Reflection;
using ArturRios.Heimdall.WebApi.Controllers;
using ArturRios.Heimdall.WebApi.Registration;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.WebApi.Security.Attributes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace ArturRios.Heimdall.WebApi.Tests;

// Unit tests for BillingWebhookController's route (UC-79): an anonymous POST the provider signs, bounded in size and
// under a per-address policy of its own, generous enough for a provider's retries yet a bound on a flood of refused
// requests, each of which writes an audit row (Threat Model TH-60).
public class BillingWebhookControllerRoutingTests
{
    [UnitFact]
    public void GivenTheWebhookAction_WhenInspected_ThenAnAnonymousBoundedPostUnderTheWebhookRateLimit()
    {
        // Given
        var method = typeof(BillingWebhookController).GetMethod(nameof(BillingWebhookController.Receive))!;

        // When
        var post = method.GetCustomAttribute<HttpPostAttribute>();
        var route = typeof(BillingWebhookController).GetCustomAttribute<RouteAttribute>();
        var limit = method.GetCustomAttribute<RequestSizeLimitAttribute>();

        // Then
        Assert.Equal("api/billing/{provider}/webhook", $"{route?.Template}/{post?.Template}");
        Assert.NotNull(method.GetCustomAttribute<AllowAnonymousAttribute>());
        Assert.NotNull(limit);
        Assert.Equal(
            RateLimitingConfiguration.BillingWebhookRateLimitPolicy,
            method.GetCustomAttribute<EnableRateLimitingAttribute>()?.PolicyName);
        Assert.Equal(300, RateLimitingConfiguration.BillingWebhookPermitLimit);
        Assert.DoesNotContain(method.GetParameters(), parameter => parameter.GetCustomAttribute<FromBodyAttribute>() is not null);
    }
}
