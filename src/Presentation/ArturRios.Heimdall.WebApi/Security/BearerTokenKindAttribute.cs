using Microsoft.AspNetCore.Mvc.ActionConstraints;
using Microsoft.IdentityModel.JsonWebTokens;

namespace ArturRios.Heimdall.WebApi.Security;

/// <summary>What a bearer token says it is: a person's, or an application's (UC-56).</summary>
public enum BearerTokenKind
{
    /// <summary>Anything that is not marked as an application's, no token and an unreadable one included.</summary>
    Person,

    /// <summary>A token whose payload carries <c>tokenKind: application</c>.</summary>
    Application
}

/// <summary>
///     Chooses between two actions on one route by what the request's bearer token says it is (FR-AP-18): the
///     action marked <see cref="BearerTokenKind.Application" /> answers a token marked as an application's, the one
///     marked <see cref="BearerTokenKind.Person" /> everything else.
/// </summary>
/// <remarks>
///     <para>
///         The payload is read, never validated: the choice is only which action validates the token. A forged token
///         marked as an application's reaches the application action, which refuses it (UC-57's check); any other
///         token reaches the person action and <c>AuthenticationMiddleware</c>, exactly as it did before application
///         tokens were accepted anywhere, so a person route still refuses an application token (TH-35).
///     </para>
///     <para>
///         Routing runs before authentication, so the application action is <c>[AllowAnonymous]</c> to the person
///         middleware, as UC-57's is, and <see cref="ApplicationTokenMiddleware" /> validates the token for it.
///     </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Method)]
public sealed class BearerTokenKindAttribute(BearerTokenKind kind) : Attribute, IActionConstraint
{
    private const string ApplicationKind = "application";
    private const string TokenKindClaim = "tokenKind";

    private static readonly JsonWebTokenHandler s_reader = new();

    public BearerTokenKind Kind { get; } = kind;

    /// <summary>Alongside the framework's own constraints (HTTP method), which run at order 0 too.</summary>
    public int Order => 0;

    public bool Accept(ActionConstraintContext context) =>
        IsApplicationToken(context.RouteContext.HttpContext.Request) == (Kind == BearerTokenKind.Application);

    /// <summary>
    ///     Whether the request's <c>Authorization: Bearer</c> token is marked as an application's. Read without
    ///     validation; a missing, unreadable or otherwise-schemed token is not.
    /// </summary>
    public static bool IsApplicationToken(HttpRequest request)
    {
        var token = request.BearerToken();

        if (token is null || !s_reader.CanReadToken(token))
        {
            return false;
        }

        try
        {
            return s_reader.ReadJsonWebToken(token).TryGetPayloadValue<string>(TokenKindClaim, out var kind) &&
                   kind == ApplicationKind;
        }
        catch (ArgumentException)
        {
            // CanReadToken checks the shape, not that each part decodes: such a token is no application's.
            return false;
        }
    }
}
