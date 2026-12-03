using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using FluentValidation;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     UC-70's request half: validates, refuses while no confirmation link can be built (AF-70f), queues the trimmed
///     address and answers one message for every valid address (FR-WL-02). Nothing here reads the list.
/// </summary>
public class JoinWaitingListCommandHandler(
    IValidator<JoinWaitingListCommand> validator,
    IWaitingListQueue queue,
    WaitingListOptions options)
    : ICommandHandlerAsync<JoinWaitingListCommand, JoinWaitingListCommandOutput>
{
    public async Task<DataOutput<JoinWaitingListCommandOutput?>> HandleAsync(
        JoinWaitingListCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<JoinWaitingListCommandOutput?>.New;

        if (!(await validator.ValidateAsync(command, cancellationToken)).IsValid)
        {
            return output.WithError(WaitingListMessages.EmailInvalid);
        }

        if (!options.IsOpen)
        {
            return output.WithError(WaitingListMessages.WaitingListClosed);
        }

        // The result is deliberately ignored: a dropped request must answer exactly as a queued one does.
        queue.TryEnqueue(new WaitingListRequest(command.Email!.Trim()));

        return output.WithData(new JoinWaitingListCommandOutput()).WithMessage(WaitingListMessages.JoinAccepted);
    }
}
