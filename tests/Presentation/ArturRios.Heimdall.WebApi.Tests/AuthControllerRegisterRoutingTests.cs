using System.Reflection;
using ArturRios.Heimdall.WebApi.Controllers;
using ArturRios.Heimdall.WebApi.Registration;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.WebApi.Security.Attributes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace ArturRios.Heimdall.WebApi.Tests;

// Unit tests for how POST /api/auth/register (UC-47, UC-68) and POST /api/auth/admin-registration (UC-69) are
// wired: an anonymous caller must reach each, at the stated route, under the credential-endpoint rate limit that
// bounds address probing (FR-SR-04) and code guessing (FR-RI-22).
public class AuthControllerRegisterRoutingTests
{
    private static MethodInfo Register => typeof(AuthController).GetMethod(nameof(AuthController.Register))!;

    private static MethodInfo RegisterAdmin => typeof(AuthController).GetMethod(nameof(AuthController.RegisterAdmin))!;

    [UnitFact]
    public void GivenTheRegisterAction_WhenInspected_ThenItAllowsAnonymousCallers()
    {
        Assert.NotNull(Register.GetCustomAttribute<AllowAnonymousAttribute>());
    }

    [UnitFact]
    public void GivenTheRegisterAction_WhenInspected_ThenItIsAPostToRegister()
    {
        var post = Register.GetCustomAttribute<HttpPostAttribute>();

        Assert.NotNull(post);
        Assert.Equal("register", post.Template);
    }

    [UnitFact]
    public void GivenTheRegisterAction_WhenInspected_ThenItIsUnderTheAuthRateLimitPolicy()
    {
        var limiting = Register.GetCustomAttribute<EnableRateLimitingAttribute>();

        Assert.NotNull(limiting);
        Assert.Equal(RateLimitingConfiguration.AuthEndpointRateLimitPolicy, limiting.PolicyName);
    }

    [UnitFact]
    public void GivenTheAdminRegistrationAction_WhenInspected_ThenAnAnonymousPostUnderTheAuthRateLimitPolicy()
    {
        // Given / When
        var post = RegisterAdmin.GetCustomAttribute<HttpPostAttribute>();
        var limiting = RegisterAdmin.GetCustomAttribute<EnableRateLimitingAttribute>();

        // Then
        Assert.NotNull(RegisterAdmin.GetCustomAttribute<AllowAnonymousAttribute>());
        Assert.Equal("admin-registration", post?.Template);
        Assert.Equal(RateLimitingConfiguration.AuthEndpointRateLimitPolicy, limiting?.PolicyName);
    }
}
