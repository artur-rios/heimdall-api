using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using Microsoft.EntityFrameworkCore;
using Application = ArturRios.Heimdall.Domain.Entities.Application;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="HardDeleteApplicationCommand" /> (UC-20, FR-AP-08): locates the application
///     inside the addressed scope in any deletion state (AF-20a) and permanently removes the record.
///     The database cascades the removal to the application's credentials (UC-53), its only
///     dependent rows; the scope and owner its foreign keys point at are left intact. Authorization is entirely the endpoint's: UC-20's only
///     actor is the System Admin, so no rule is left for the handler to apply. A failure of the
///     delete is returned as errors on the <see cref="DataOutput{T}" /> rather than thrown.
/// </summary>
/// <remarks>
///     <b>The invitations before the application</b> (#260). The registration invitations the application sent
///     stop naming it first, in the same transaction, and then its row is deleted: the order every write takes
///     the two in (<see cref="IScopeCascades" />). Left to the invitations' foreign key (<c>ON DELETE SET
///     NULL</c>), they would be reached after the application's row is locked, while the application's own
///     request for a new code to an address that has one holds the earlier invitation and waits to name the
///     application — each waiting on the other until PostgreSQL ends one. The invitations are locked in
///     ascending id order before they are cleared (<see cref="IScopeCascades.LockInvitationsAsync" />), the
///     order every transaction takes several invitations in.
/// </remarks>
public class HardDeleteApplicationCommandHandler(
    IAsyncReadOnlyRepository<Application, long> applicationReader,
    IAsyncRepository<Application, long> applicationWriter,
    IScopeCascades scopeCascades,
    IWriteTransactions transactions)
    : ICommandHandlerAsync<HardDeleteApplicationCommand, HardDeleteApplicationCommandOutput>
{
    public async Task<DataOutput<HardDeleteApplicationCommandOutput?>> HandleAsync(
        HardDeleteApplicationCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<HardDeleteApplicationCommandOutput?>.New;

        // AF-20a: the application must exist inside the addressed scope. The lookup omits an
        // !IsDeleted filter — a logically deleted application, whether by UC-19 or by UC-04's cascade
        // from its scope, is exactly what a cleanup pass starts from and must still be purgeable, the
        // same call UC-05 and UC-10 make. The route's scopeId qualifies it: an unknown application,
        // an unknown scope, and an application living in another scope are all one 404, because the
        // addressed resource genuinely does not exist in any of the three cases. A repeated call
        // lands here too — the row is already gone, and UC-20 has no idempotent path.
        var application = await applicationReader.Query()
            .FirstOrDefaultAsync(x => x.PublicId == command.Id && x.Scope.PublicId == command.ScopeId, cancellationToken);

        if (application is null)
        {
            return output.WithError(ApplicationMessages.ApplicationNotFound);
        }

        // UC-20 step 2: remove the record for good. No dependent is deleted first — no entity carries
        // a foreign key to an application, so no foreign key can be violated and there is no total to
        // report, unlike the scope and person hard deletes.
        // One transaction, so the invitations keep their sender's name when the delete does not go through:
        // leaving it by a return or an exception before the commit rolls it back.
        await using var transaction = await transactions.BeginAsync();

        // Locked in id order first: the statement that clears them follows the table (IScopeCascades).
        await scopeCascades.LockInvitationsAsync([], [], [application.Id]);
        await scopeCascades.ForgetSentInvitationsAsync([], [application.Id]);

        var delete = await applicationWriter.DeleteAsync(application, cancellationToken);

        if (!delete.Success)
        {
            return output.WithErrors(delete.Errors);
        }

        await transaction.CommitAsync();

        // UC-20 step 3.
        return output
            .WithData(new HardDeleteApplicationCommandOutput { Id = application.PublicId })
            .WithMessage(ApplicationMessages.ApplicationHardDeletedSuccessfully);
    }
}
