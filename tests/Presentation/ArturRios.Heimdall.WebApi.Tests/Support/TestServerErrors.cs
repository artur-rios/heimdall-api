using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.WebApi.Security;
using Microsoft.AspNetCore.Http;

namespace ArturRios.Heimdall.WebApi.Tests.Support;

/// <summary>The <see cref="IServerErrorExplainer" /> of a handler a test builds itself.</summary>
public static class TestServerErrors
{
    /// <summary>
    ///     The host's own explainer with no request behind it: the handler answers the test, no line is written for
    ///     its answer, and a reason it gives is kept nowhere.
    /// </summary>
    public static IServerErrorExplainer OutsideARequest { get; } =
        new HttpContextServerErrorExplainer(new HttpContextAccessor());
}
