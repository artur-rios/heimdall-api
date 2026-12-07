using ArturRios.Heimdall.Query.Input;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Mediator.Query;
using ArturRios.Output;
using ArturRios.Util.WebApi.AspNetCore;
using ArturRios.Util.WebApi.Security.Attributes;
using Microsoft.AspNetCore.Mvc;

namespace ArturRios.Heimdall.WebApi.Controllers;

/// <summary>
///     The plans the public page offers (FR-BI-13, <c>GET /api/plans</c>). Public, and left without a rate-limit
///     policy: the answer comes from a cache that asks the payment provider at most once an hour (once a minute after
///     a failure), one fetch at a time, so a flood of requests costs the provider nothing more. The request that
///     starts a fetch, and those arriving during it, wait for it, bounded by the provider's timeout.
/// </summary>
[Route("api/plans")]
public class PlanController(QueryMediator queryMediator) : Controller
{
    /// <summary>
    ///     The public plans by size, each with its limits and the payment provider's monthly and yearly prices. A price
    ///     is <c>null</c> when billing is off or the provider has not answered. Public — no authentication required.
    /// </summary>
    [HttpGet]
    [Route("")]
    [AllowAnonymous]
    public async Task<ActionResult<DataOutput<IReadOnlyList<PlanOutput>?>>> List()
    {
        var result = await queryMediator.ExecuteQueryAsync<ListPlansQuery, PlanListOutput>(
            new ListPlansQuery(), HttpContext.RequestAborted);

        // The list is the answer: the wrapper only carries it through the mediator.
        var plans = DataOutput<IReadOnlyList<PlanOutput>?>.New.WithData(result.Data?.Plans ?? []);

        return plans.ToActionResult(statusMap: CustomerAccountMessageMap.StatusCodes);
    }
}
