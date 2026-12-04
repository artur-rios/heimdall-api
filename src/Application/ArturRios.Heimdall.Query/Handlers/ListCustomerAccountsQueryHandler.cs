using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Query.Input;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Mediator.Query.Interfaces;
using ArturRios.Output;
using FluentValidation;

namespace ArturRios.Heimdall.Query.Handlers;

/// <summary>
///     Handles <see cref="ListCustomerAccountsQuery" /> (UC-81's list): the accounts, oldest first, filtered by their
///     effective status. Each page's usage is counted account by account, by the rule the limits apply (at most a
///     hundred accounts a page).
/// </summary>
public class ListCustomerAccountsQueryHandler(
    CustomerAccountViews views,
    IValidator<ListCustomerAccountsQuery> validator)
    : IPaginatedQueryHandlerAsync<ListCustomerAccountsQuery, CustomerAccountOutput>
{
    public async Task<PaginatedOutput<CustomerAccountOutput>> HandleAsync(
        ListCustomerAccountsQuery query, CancellationToken cancellationToken = default)
    {
        var output = PaginatedOutput<CustomerAccountOutput>.New;
        var validation = await validator.ValidateAsync(query, cancellationToken);

        if (!validation.IsValid)
        {
            return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
        }

        var now = DateTime.UtcNow;
        CustomerAccountStatuses? status =
            CustomerAccountViews.TryParseStatus(query.Status, out var parsed) ? parsed : null;

        var page = await views.List(status, now)
            .PaginateAsync(query.PageNumber, query.PageSize, orderBy: null, cancellationToken: cancellationToken);

        var items = new List<CustomerAccountOutput>();

        foreach (var account in page.Data ?? [])
        {
            items.Add(CustomerAccountOutputs.Of(await views.ViewAsync(account, now, cancellationToken)));
        }

        return output.WithData(items).WithPagination(page.PageNumber, page.PageSize, page.TotalItems);
    }
}
