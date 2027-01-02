using ArturRios.Heimdall.Command.Services;

namespace ArturRios.Heimdall.WebApi.Security;

/// <summary>
///     <see cref="IServerErrorExplainer" /> that hands the reason to <see cref="ServerErrorLoggingFilter" />, which
///     writes it on the current request's line (#426). Outside a request, in a scheduled pass, there is no line to
///     write it on, and nothing is kept.
/// </summary>
public class HttpContextServerErrorExplainer(IHttpContextAccessor httpContextAccessor) : IServerErrorExplainer
{
    public void Explain(string reason)
    {
        if (httpContextAccessor.HttpContext is { } httpContext)
        {
            ServerErrorLoggingFilter.Explain(httpContext, reason);
        }
    }
}
