using ArturRios.Heimdall.Shared.Security;

namespace ArturRios.Heimdall.WebApi.Security;

/// <summary>
///     Validates an application's bearer token offline on the endpoints meant for one — those marked
///     <see cref="BearerTokenKindAttribute" /> with <see cref="BearerTokenKind.Application" /> — and makes it the
///     request's <see cref="ApplicationActor" /> when it validates (FR-AP-18). It never answers a request itself: an
///     invalid token leaves no actor, and the action answers 401.
/// </summary>
/// <remarks>
///     It runs after routing and authentication and before the rate limiter, so the account-creation limit counts a
///     validated application in a bucket of its own, and a forged token naming an application spends nothing of
///     that application's (TH-69). Whether the application, its credential and its scope are still live is the
///     handler's question, asked of the database.
/// </remarks>
public sealed class ApplicationTokenMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, IApplicationTokenValidator validator)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<BearerTokenKindAttribute>() is
            { Kind: BearerTokenKind.Application } &&
            await validator.ValidateAsync(context.Request.BearerToken()) is { } principal)
        {
            context.Items[ApplicationActor.ItemKey] = principal;
        }

        await next(context);
    }
}
