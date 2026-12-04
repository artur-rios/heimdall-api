using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using FluentValidation;

namespace ArturRios.Heimdall.Query.Input.Validation;

public class ListCustomerAccountsQueryValidator : PaginatedQueryValidator<ListCustomerAccountsQuery>
{
    public ListCustomerAccountsQueryValidator()
    {
        RuleFor(query => query.Status)
            .Must(status => CustomerAccountViews.TryParseStatus(status, out _))
            .When(query => query.Status is not null)
            .WithMessage(CustomerAccountMessages.StatusUnknown);
    }
}
