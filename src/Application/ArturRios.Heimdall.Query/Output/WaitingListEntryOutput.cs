using ArturRios.Mediator.Query;

namespace ArturRios.Heimdall.Query.Output;

/// <summary>A waiting-list entry as a System Admin sees it (UC-72). Never its token digest.</summary>
public class WaitingListEntryOutput : QueryOutput
{
    public Guid Id { get; init; }

    public string Email { get; init; } = string.Empty;

    public DateTime JoinedAt { get; init; }

    public DateTime? ConfirmedAt { get; init; }

    /// <summary>When the entry was invited to become a customer (UC-74); <c>null</c> while it waits.</summary>
    public DateTime? InvitedAt { get; init; }
}
