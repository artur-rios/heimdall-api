using System.Threading.Channels;
using ArturRios.Heimdall.Command.Services;

namespace ArturRios.Heimdall.WebApi.Email;

/// <summary>
///     The in-process queue between UC-70's handler and <see cref="WaitingListDispatcher" />. Bounded, never blocks
///     the caller, and holds nothing but the address for the moments a request waits. Shaped exactly like
///     <see cref="PasswordRecoveryQueue" />, whose remarks explain why it is in memory rather than a response-time
///     floor or a database outbox; a restart drops what is queued, and the caller simply joins again.
/// </summary>
public sealed class WaitingListQueue(ILogger<WaitingListQueue> logger) : IWaitingListQueue
{
    /// <summary>Requests held at most while the dispatcher catches up.</summary>
    public const int Capacity = 1024;

    private readonly Channel<WaitingListRequest> _channel = Channel.CreateBounded<WaitingListRequest>(
        new BoundedChannelOptions(Capacity)
        {
            // Wait, not one of the Drop modes: see PasswordRecoveryQueue.
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true
        });

    /// <summary>The dispatcher's end of the queue.</summary>
    public ChannelReader<WaitingListRequest> Reader => _channel.Reader;

    public bool TryEnqueue(WaitingListRequest request)
    {
        if (_channel.Writer.TryWrite(request))
        {
            return true;
        }

        // No address in the log (NFR-22).
        logger.LogWarning(
            "The waiting-list queue is full ({Capacity}); a waiting-list request was dropped", Capacity);

        return false;
    }
}
