using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     UC-71 (FR-WL-04): sets the entry's first <c>ConfirmedAt</c> and keeps it after. A missing token, or one that
///     names no entry — never issued, replaced by a later email, or its entry gone — is one answer (AF-71a).
/// </summary>
public class ConfirmWaitingListEntryCommandHandler(IWaitingList waitingList)
    : ICommandHandlerAsync<ConfirmWaitingListEntryCommand, WaitingListEntryCommandOutput>
{
    public async Task<DataOutput<WaitingListEntryCommandOutput?>> HandleAsync(
        ConfirmWaitingListEntryCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<WaitingListEntryCommandOutput?>.New;

        if (string.IsNullOrWhiteSpace(command.Token))
        {
            return output.WithError(WaitingListMessages.InvalidLink);
        }

        var entry = await waitingList.ConfirmAsync(SingleUseTokenHash.Of(command.Token.Trim()), DateTime.UtcNow);

        return entry is null
            ? output.WithError(WaitingListMessages.InvalidLink)
            : output.WithData(new WaitingListEntryCommandOutput { Id = entry.PublicId })
                .WithMessage(WaitingListMessages.Confirmed);
    }
}
