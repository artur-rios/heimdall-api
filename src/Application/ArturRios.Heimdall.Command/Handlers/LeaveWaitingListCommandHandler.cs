using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     UC-71 (FR-WL-05): deletes the entry the token names, confirmed or not. The entry is read first only to name
///     it in the audit trail; the delete decides, so a concurrent leave or removal answers as an unknown token
///     (AF-71a).
/// </summary>
public class LeaveWaitingListCommandHandler(
    IAsyncReadOnlyRepository<WaitingListEntry, long> entryReader,
    IWaitingList waitingList)
    : ICommandHandlerAsync<LeaveWaitingListCommand, WaitingListEntryCommandOutput>
{
    public async Task<DataOutput<WaitingListEntryCommandOutput?>> HandleAsync(
        LeaveWaitingListCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<WaitingListEntryCommandOutput?>.New;

        if (string.IsNullOrWhiteSpace(command.Token))
        {
            return output.WithError(WaitingListMessages.InvalidLink);
        }

        var tokenHash = SingleUseTokenHash.Of(command.Token.Trim());
        var entry = await entryReader.Query()
            .FirstOrDefaultAsync(x => x.ConfirmationTokenHash == tokenHash, cancellationToken);

        if (entry is null || !await waitingList.DeleteByTokenAsync(tokenHash))
        {
            return output.WithError(WaitingListMessages.InvalidLink);
        }

        return output.WithData(new WaitingListEntryCommandOutput { Id = entry.PublicId })
            .WithMessage(WaitingListMessages.Left);
    }
}
