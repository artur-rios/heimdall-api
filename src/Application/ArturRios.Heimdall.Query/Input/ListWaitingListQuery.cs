using ArturRios.Mediator.Query;

namespace ArturRios.Heimdall.Query.Input;

/// <summary>UC-72: a page of the waiting list. <see cref="Confirmed" /> defaults to <c>true</c> (FR-WL-06).</summary>
public class ListWaitingListQuery : BaseQuery
{
    public bool? Confirmed { get; set; }
}
