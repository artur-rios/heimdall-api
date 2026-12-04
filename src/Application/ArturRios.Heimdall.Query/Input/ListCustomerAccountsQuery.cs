using ArturRios.Mediator.Query;

namespace ArturRios.Heimdall.Query.Input;

/// <summary>UC-81: the customer accounts, oldest first, all or those effectively in <see cref="Status" />.</summary>
public class ListCustomerAccountsQuery : BaseQuery
{
    /// <summary><c>noPlan</c>, <c>active</c>, <c>pastDue</c> or <c>suspended</c>; every account when absent.</summary>
    public string? Status { get; set; }
}
