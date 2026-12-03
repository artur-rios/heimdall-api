namespace ArturRios.Heimdall.Command.Services;

/// <summary>A join to process after the caller has been answered (UC-70, FR-WL-02). The address is trimmed.</summary>
public sealed record WaitingListRequest(string Email);

/// <summary>The in-process queue between UC-70's handler and the waiting-list dispatcher.</summary>
public interface IWaitingListQueue
{
    /// <summary><c>false</c> when the queue is full and the request was dropped; the caller answers the same either way.</summary>
    bool TryEnqueue(WaitingListRequest request);
}
