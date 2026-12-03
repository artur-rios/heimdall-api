using System.Reflection;
using ArturRios.Util.WebApi.Security.Attributes;
using Microsoft.AspNetCore.Mvc;

namespace ArturRios.Heimdall.WebApi.Controllers;

/// <summary>What the API says about itself.</summary>
/// <param name="Version">The release version, as in the CHANGELOG (for example <c>6.0.0</c>).</param>
public sealed record AboutResponse(string Version);

/// <summary>
///     Reports the version the API runs (System Requirements Document §5.8, <c>GET /api/about</c>). Public, like
///     the liveness check: it reveals a release number the CHANGELOG already publishes, reads nothing, and so is
///     left without a rate-limit policy, as <see cref="HealthCheckController" />'s anonymous endpoints are.
/// </summary>
[Route("api/about")]
public class AboutController : Controller
{
    private static readonly string s_version = ReadVersion();

    /// <summary>The release version of the running API. Public — no authentication required.</summary>
    [HttpGet]
    [Route("")]
    [AllowAnonymous]
    public ActionResult<AboutResponse> About() => Ok(new AboutResponse(s_version));

    // The informational version carries "+<commit sha>" after the release number; only the number is shown.
    private static string ReadVersion()
    {
        var informational = typeof(Program).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

        var plus = informational.IndexOf('+');

        return plus < 0 ? informational : informational[..plus];
    }
}
