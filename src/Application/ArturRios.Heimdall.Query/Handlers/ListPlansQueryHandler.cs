using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Query.Input;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Mediator.Query.Interfaces;
using ArturRios.Output;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Query.Handlers;

/// <summary>
///     Handles <see cref="ListPlansQuery" /> (FR-BI-13): the public plans by size, each with the price of both cycles
///     when the payment provider answered it. Plan codes are matched without regard to case.
/// </summary>
public class ListPlansQueryHandler(IAsyncReadOnlyRepository<Plan, long> plans, IPlanPrices prices)
    : IQueryHandlerAsync<ListPlansQuery, PlanListOutput>
{
    public async Task<DataOutput<PlanListOutput?>> HandleAsync(
        ListPlansQuery query, CancellationToken cancellationToken = default)
    {
        var rows = await plans.Query()
            .Where(x => x.IsPublic)
            .OrderBy(x => x.MaxScopes)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);
        var priced = await prices.GetAsync(cancellationToken);

        IReadOnlyList<PlanOutput> outputs =
        [
            .. rows.Select(plan => new PlanOutput
            {
                Code = plan.Code,
                Name = plan.Name,
                MaxScopes = plan.MaxScopes,
                MaxUsers = plan.MaxUsers,
                MonthlyPrice = PriceOf(priced, plan.Code, BillingCycles.Monthly),
                YearlyPrice = PriceOf(priced, plan.Code, BillingCycles.Yearly)
            })
        ];

        return DataOutput<PlanListOutput?>.New.WithData(new PlanListOutput { Plans = outputs });
    }

    private static PriceOutput? PriceOf(IReadOnlyList<PlanPrice> priced, string code, BillingCycles cycle) =>
        priced.FirstOrDefault(x => x.Cycle == cycle && string.Equals(x.PlanCode, code, StringComparison.OrdinalIgnoreCase))
            is { } price
            ? new PriceOutput { Amount = price.Amount, CurrencyCode = price.CurrencyCode }
            : null;
}
