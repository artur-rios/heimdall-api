using System.Reflection;
using ArturRios.Heimdall.WebApi.Controllers;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace ArturRios.Heimdall.WebApi.Tests;

// Unit tests for WaitingListController's anonymous routes (UC-70, UC-71): each is an anonymous POST under the
// anonymous authentication endpoints' rate limit (AF-70e, AF-71c).
public class WaitingListControllerRoutingTests
{
    [UnitTheory]
    [InlineData(nameof(WaitingListController.Join), "waiting-list")]
    public void GivenAnAnonymousAction_WhenInspected_ThenAnAnonymousPostUnderTheAuthRateLimitPolicy(
        string action, string template)
    {
        // Given
        var method = typeof(WaitingListController).GetMethod(action)!;

        // When
        var post = method.GetCustomAttribute<HttpPostAttribute>();
        var limiting = method.GetCustomAttribute<EnableRateLimitingAttribute>();

        // Then
        Assert.NotNull(method.GetCustomAttribute<AllowAnonymousAttribute>());
        Assert.Equal(template, post?.Template);
        Assert.Equal(RateLimitingConfiguration.AuthEndpointRateLimitPolicy, limiting?.PolicyName);
    }
}
