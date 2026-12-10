using System.Security.Claims;
using ArturRios.Heimdall.WebApi.Security;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ActionConstraints;
using Microsoft.AspNetCore.Routing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace ArturRios.Heimdall.WebApi.Tests;

// Unit tests for BearerTokenKindAttribute (FR-AP-18, TH-35): it picks which of two actions on one route answers a
// request, by what the bearer token's payload says it is, without validating it. A token marked as an application's
// goes to the application action, which validates it; anything else, a token that cannot be read included, goes to
// the person action, which behaves as it always has.
public class BearerTokenKindAttributeTests
{
    /// <summary>A token whose payload carries <c>tokenKind: application</c>, unsigned: the constraint never checks.</summary>
    internal static string UnsignedApplicationToken() =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity([new Claim("tokenKind", "application"), new Claim("id", Guid.NewGuid().ToString())])
        });

    private static bool Accepts(BearerTokenKind kind, string? authorization)
    {
        var context = new DefaultHttpContext();

        if (authorization is not null)
        {
            context.Request.Headers.Authorization = authorization;
        }

        return new BearerTokenKindAttribute(kind).Accept(
            new ActionConstraintContext { RouteContext = new RouteContext(context) });
    }

    [UnitTheory]
    [InlineData("Bearer")]
    [InlineData("bearer")]
    public void GivenATokenMarkedAsAnApplications_WhenMatched_ThenOnlyTheApplicationActionAccepts(string scheme)
    {
        // Given a token whose payload says it is an application's, signed or not
        var header = $"{scheme} {UnsignedApplicationToken()}";

        // When / Then
        Assert.True(Accepts(BearerTokenKind.Application, header));
        Assert.False(Accepts(BearerTokenKind.Person, header));
    }

    [UnitFact]
    public void GivenAPersonToken_WhenMatched_ThenOnlyThePersonActionAccepts()
    {
        // Given
        var header = $"Bearer {TestTokens.ForRole(1)}";

        // When / Then
        Assert.True(Accepts(BearerTokenKind.Person, header));
        Assert.False(Accepts(BearerTokenKind.Application, header));
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Bearer ")]
    [InlineData("Bearer not-a-token")]
    [InlineData("Bearer a.b.c")]
    [InlineData("Basic dXNlcjpwYXNz")]
    public void GivenNoOrAnUnreadableToken_WhenMatched_ThenThePersonActionAccepts(string? header)
    {
        // When / Then the person action answers it, as it did before application tokens reached the route
        Assert.True(Accepts(BearerTokenKind.Person, header));
        Assert.False(Accepts(BearerTokenKind.Application, header));
    }

    [UnitFact]
    public void GivenAnApplicationTokenUnderAnotherScheme_WhenMatched_ThenThePersonActionAccepts()
    {
        // Given
        var header = $"Token {UnsignedApplicationToken()}";

        // When / Then
        Assert.True(Accepts(BearerTokenKind.Person, header));
        Assert.False(Accepts(BearerTokenKind.Application, header));
    }
}
