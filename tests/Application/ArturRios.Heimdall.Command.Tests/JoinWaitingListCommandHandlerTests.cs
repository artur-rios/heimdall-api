using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Input.Validation;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for JoinWaitingListCommandHandler (UC-70, FR-WL-01, FR-WL-02): like UC-47's request path, nothing it
// answers may depend on the address — it validates, refuses while no confirmation link can be built (AF-70f),
// queues the trimmed address and answers. Whether the address is new is WaitingListProcessor's business.
public class JoinWaitingListCommandHandlerTests
{
    private sealed class RecordingQueue(bool accepts = true) : IWaitingListQueue
    {
        public List<WaitingListRequest> Queued { get; } = [];

        public bool TryEnqueue(WaitingListRequest request)
        {
            if (accepts)
            {
                Queued.Add(request);
            }

            return accepts;
        }
    }

    private static JoinWaitingListCommandHandler Handler(RecordingQueue queue, bool open = true) =>
        new(new JoinWaitingListCommandValidator(), queue, new WaitingListOptions(open));

    [UnitFact]
    public async Task GivenAValidAddress_WhenJoined_ThenAcceptedAndTheTrimmedAddressIsQueued()
    {
        // Given
        var queue = new RecordingQueue();

        // When
        var output = await Handler(queue).HandleAsync(new JoinWaitingListCommand { Email = "  ada@test.local " });

        // Then
        Assert.True(output.Success);
        Assert.Equal([WaitingListMessages.JoinAccepted], output.Messages);
        Assert.Equal([new WaitingListRequest("ada@test.local")], queue.Queued);
    }

    [UnitFact]
    public async Task GivenAFullQueue_WhenJoined_ThenTheSameAnswer()
    {
        // Given — a dropped request must answer exactly as a queued one does (FR-WL-02)
        var queue = new RecordingQueue(accepts: false);

        // When
        var output = await Handler(queue).HandleAsync(new JoinWaitingListCommand { Email = "ada@test.local" });

        // Then
        Assert.True(output.Success);
        Assert.Equal([WaitingListMessages.JoinAccepted], output.Messages);
    }

    [UnitFact]
    public async Task GivenAnInvalidAddress_WhenJoined_ThenEmailInvalidAndNothingQueued()
    {
        // Given
        var queue = new RecordingQueue();

        // When
        var output = await Handler(queue).HandleAsync(new JoinWaitingListCommand { Email = "not-an-address" });

        // Then
        Assert.False(output.Success);
        Assert.Equal([WaitingListMessages.EmailInvalid], output.Errors);
        Assert.Empty(queue.Queued);
    }

    [UnitFact]
    public async Task GivenNoWaitingListLink_WhenJoined_ThenClosedAndNothingQueued()
    {
        // Given
        var queue = new RecordingQueue();

        // When
        var output = await Handler(queue, open: false).HandleAsync(new JoinWaitingListCommand { Email = "ada@test.local" });

        // Then
        Assert.False(output.Success);
        Assert.Equal([WaitingListMessages.WaitingListClosed], output.Errors);
        Assert.Empty(queue.Queued);
    }
}
