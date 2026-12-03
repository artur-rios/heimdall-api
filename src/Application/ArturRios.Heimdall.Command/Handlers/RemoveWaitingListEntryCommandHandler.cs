using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>UC-73 (FR-WL-07): deletes the entry; one removed a moment earlier is as absent as an unknown one (AF-73a).</summary>
public class RemoveWaitingListEntryCommandHandler(IWaitingList waitingList)
    : ICommandHandlerAsync<RemoveWaitingListEntryCommand, WaitingListEntryCommandOutput>
{
    public async Task<DataOutput<WaitingListEntryCommandOutput?>> HandleAsync(
        RemoveWaitingListEntryCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<WaitingListEntryCommandOutput?>.New;

        return await waitingList.DeleteAsync(command.EntryId)
            ? output.WithData(new WaitingListEntryCommandOutput { Id = command.EntryId })
                .WithMessage(WaitingListMessages.EntryRemoved)
            : output.WithError(WaitingListMessages.EntryNotFound);
    }
}
