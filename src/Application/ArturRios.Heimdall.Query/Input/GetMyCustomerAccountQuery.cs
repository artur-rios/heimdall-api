using ArturRios.Heimdall.Shared.Security;
using ArturRios.Mediator.Query;

namespace ArturRios.Heimdall.Query.Input;

/// <summary>UC-75: the caller's own customer account.</summary>
public class GetMyCustomerAccountQuery : BaseQuery, IActorScoped
{
    public Guid ActingPersonId { get; set; }

    public int ActingRole { get; set; }
}
