using ArturRios.Heimdall.Shared.Security;
using ArturRios.Heimdall.WebApi.Security;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Http;

namespace ArturRios.Heimdall.WebApi.Tests;

// Unit tests for ApplicationTokenMiddleware and the application actor it leaves on the request (FR-AP-18): on an
// endpoint meant for application tokens, a token that validates offline becomes the request's application actor,
// which the rate limiter, the audit trail and the action read; a token that does not leaves none; and no other
// endpoint has its token read at all.
public class ApplicationTokenMiddlewareTests
{
    private static readonly ApplicationTokenPrincipal s_principal =
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow.AddMinutes(10));

    private static DefaultHttpContext Request(BearerTokenKind? endpointKind, string token = "the-token")
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = $"Bearer {token}";

        var metadata = endpointKind is { } kind
            ? new EndpointMetadataCollection(new BearerTokenKindAttribute(kind))
            : new EndpointMetadataCollection();
        context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, metadata, "test"));

        return context;
    }

    /// <summary>Answers every token with the principal it was given and counts the calls.</summary>
    private sealed class FakeValidator(ApplicationTokenPrincipal? principal) : IApplicationTokenValidator
    {
        public int Calls { get; private set; }

        public string? LastToken { get; private set; }

        public Task<ApplicationTokenPrincipal?> ValidateAsync(string? token)
        {
            Calls++;
            LastToken = token;
            return Task.FromResult(principal);
        }
    }

    private static async Task<bool> RunAsync(HttpContext context, FakeValidator validator)
    {
        var reachedNext = false;
        var middleware = new ApplicationTokenMiddleware(_ =>
        {
            reachedNext = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context, validator);

        return reachedNext;
    }

    [UnitFact]
    public async Task GivenAValidApplicationTokenOnAnApplicationEndpoint_WhenInvoked_ThenThePrincipalIsTheActor()
    {
        // Given
        var context = Request(BearerTokenKind.Application);
        var validator = new FakeValidator(s_principal);

        // When
        var reachedNext = await RunAsync(context, validator);

        // Then
        Assert.True(reachedNext);
        Assert.Equal("the-token", validator.LastToken);
        Assert.Equal(s_principal, context.GetApplicationActor());
    }

    [UnitFact]
    public async Task GivenATokenThatDoesNotValidate_WhenInvoked_ThenThereIsNoActorAndTheRequestGoesOn()
    {
        // Given a forged token, or an expired one
        var context = Request(BearerTokenKind.Application);
        var validator = new FakeValidator(null);

        // When
        var reachedNext = await RunAsync(context, validator);

        // Then the action answers it, with its own 401
        Assert.True(reachedNext);
        Assert.Null(context.GetApplicationActor());
    }

    [UnitTheory]
    [InlineData(BearerTokenKind.Person)]
    [InlineData(null)]
    public async Task GivenAValidApplicationTokenOnAnotherEndpoint_WhenInvoked_ThenNothingIsRead(
        BearerTokenKind? endpointKind)
    {
        // Given
        var context = Request(endpointKind);
        var validator = new FakeValidator(s_principal);

        // When
        var reachedNext = await RunAsync(context, validator);

        // Then
        Assert.True(reachedNext);
        Assert.Null(context.GetApplicationActor());
        Assert.Equal(0, validator.Calls);
    }

    [UnitFact]
    public void GivenAnApplicationActor_WhenTheAuditReadsTheCaller_ThenItIsTheApplicationAndNoPerson()
    {
        // Given
        var context = Request(BearerTokenKind.Application);
        context.Items[ApplicationActor.ItemKey] = s_principal;
        var accessor = new HttpContextActorAccessor(new HttpContextAccessor { HttpContext = context });

        // When / Then
        Assert.Equal(s_principal.ApplicationId, accessor.ActorApplicationId);
        Assert.Null(accessor.ActorPersonId);
        Assert.Null(accessor.ActorRole);
    }
}
