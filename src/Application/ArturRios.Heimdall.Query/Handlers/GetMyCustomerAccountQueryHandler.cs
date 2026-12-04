using ArturRios.Heimdall.Query.Input;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Mediator.Query.Interfaces;
using ArturRios.Output;

namespace ArturRios.Heimdall.Query.Handlers;

/// <summary>Handles <see cref="GetMyCustomerAccountQuery" /> (UC-75): the account the caller holds, or 404.</summary>
public class GetMyCustomerAccountQueryHandler(CustomerAccountViews views)
    : IQueryHandlerAsync<GetMyCustomerAccountQuery, CustomerAccountOutput>
{
    public async Task<DataOutput<CustomerAccountOutput?>> HandleAsync(
        GetMyCustomerAccountQuery query, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<CustomerAccountOutput?>.New;

        return await views.ByHolderAsync(query.ActingPersonId, cancellationToken) is { } view
            ? output.WithData(CustomerAccountOutputs.Of(view))
            : output.WithError(CustomerAccountMessages.NoCustomerAccount);
    }
}
