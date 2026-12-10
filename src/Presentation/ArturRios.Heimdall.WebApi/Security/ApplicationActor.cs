using ArturRios.Heimdall.Shared.Security;

namespace ArturRios.Heimdall.WebApi.Security;

/// <summary>
///     The application acting on a request through its own token (FR-AP-18), as
///     <see cref="ApplicationTokenMiddleware" /> leaves it once the token validates offline. The rate limiter counts
///     the request against it, the audit trail names it, and the action hands it to the handler, which checks it
///     against the database.
/// </summary>
public static class ApplicationActor
{
    /// <summary>The <see cref="HttpContext.Items" /> key the principal is kept under.</summary>
    public const string ItemKey = "Heimdall.ApplicationActor";

    private const string Scheme = "Bearer ";

    /// <summary>The request's application actor, or <c>null</c> when the request has none.</summary>
    public static ApplicationTokenPrincipal? GetApplicationActor(this HttpContext context) =>
        context.Items.TryGetValue(ItemKey, out var value) ? value as ApplicationTokenPrincipal : null;

    /// <summary>
    ///     The token of a <c>Bearer</c> <c>Authorization</c> header, or <c>null</c>. The scheme is matched
    ///     case-insensitively (RFC 9110 §11.1); any other scheme, or none, is no token, and so is an empty one.
    /// </summary>
    public static string? BearerToken(this HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();

        if (!header.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var token = header[Scheme.Length..].Trim();

        return token.Length == 0 ? null : token;
    }
}
