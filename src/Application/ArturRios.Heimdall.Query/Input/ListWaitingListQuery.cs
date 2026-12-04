using ArturRios.Mediator.Query;

namespace ArturRios.Heimdall.Query.Input;

/// <summary>UC-72: a page of the waiting list. <see cref="Confirmed" /> defaults to <c>true</c> (FR-WL-06).</summary>
public class ListWaitingListQuery : BaseQuery
{
    public bool? Confirmed { get; set; }

    /// <summary>
    ///     With <c>false</c>, only the entries not yet invited to become a customer; with <c>true</c>, only those
    ///     invited (UC-72). Every entry when absent.
    /// </summary>
    public bool? Invited { get; set; }
}
