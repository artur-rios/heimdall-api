using System.Reflection;
using ArturRios.Heimdall.WebApi.Controllers;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.WebApi.Security.Attributes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace ArturRios.Heimdall.WebApi.Tests;

// Unit tests for BillingWebhookController's route (UC-79): an anonymous POST the provider signs, bounded in size and
// left without a rate-limit policy, since a provider's retries must never be refused.
public class BillingWebhookControllerRoutingTests
{
    [UnitFact]
    public void GivenTheWebhookAction_WhenInspected_ThenAnAnonymousBoundedPostWithoutRateLimit()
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
        Assert.Null(method.GetCustomAttribute<EnableRateLimitingAttribute>());
        Assert.Null(typeof(BillingWebhookController).GetCustomAttribute<EnableRateLimitingAttribute>());
        Assert.DoesNotContain(method.GetParameters(), parameter => parameter.GetCustomAttribute<FromBodyAttribute>() is not null);
    }
}
