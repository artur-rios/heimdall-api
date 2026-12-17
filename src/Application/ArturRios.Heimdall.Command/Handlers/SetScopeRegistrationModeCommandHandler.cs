using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="SetScopeRegistrationModeCommand" /> (UC-62, FR-RI-04): the same order of checks as
///     <see cref="SetSelfRegistrationCommandHandler" /> — the mode is stated (AF-62a), the scope is live
///     (AF-62b), a Scope Admin actor owns it (AF-62c) — then writes the mode and returns the scope. A scope
///     whose Google sign-in is on is not closed (AF-62d, FR-RI-03), and its open invitations are left as they
///     are (FR-RI-05).
/// </summary>
public class SetScopeRegistrationModeCommandHandler(
    IValidator<SetScopeRegistrationModeCommand> validator,
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IAtomicWrites atomicWrites,
    IScopeOwnershipChecker scopeOwnership)
    : ICommandHandlerAsync<SetScopeRegistrationModeCommand, SetScopeRegistrationModeCommandOutput>
{
    public async Task<DataOutput<SetScopeRegistrationModeCommandOutput?>> HandleAsync(
        SetScopeRegistrationModeCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<SetScopeRegistrationModeCommandOutput?>.New;

        var validation = await validator.ValidateAsync(command, cancellationToken);

        if (!validation.IsValid)
        {
            return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
        }

        var scope = await scopeReader.Query()
            .FirstOrDefaultAsync(x => x.PublicId == command.Id && !x.IsDeleted, cancellationToken);

        if (scope is null)
        {
            return output.WithError(ScopeMessages.ScopeNotFound);
        }

        var scopeAccess = await scopeOwnership.CheckAsync(
            command.ActingRole,
            command.ActingPersonId,
            scope.Id,
            ScopeIntents.Change,
            cancellationToken);
        if (scopeAccess != ScopeAccess.Allowed)
        {
            return output.WithError(scopeAccess == ScopeAccess.Suspended
                ? CustomerAccountMessages.AccountSuspended
                : ScopeMessages.NotScopeOwner);
        }

        var ownerIds = await scopeReader.Query()
            .Where(x => x.PublicId == command.Id)
            .SelectMany(x => x.Owners.Select(owner => owner.Person.PublicId))
            .ToListAsync(cancellationToken);

        // UC-62 step 5: the mode and UpdatedAt alone, by one conditional write — the scope still live and, to
        // close it, its Google sign-in off — so a deletion or a Google switch since the read above is caught
        // by the write rather than overwritten by it.
        var mode = command.Mode!.Value;

        if (!await atomicWrites.TrySetRegistrationModeAsync(scope, mode, DateTime.UtcNow))
        {
            return output.WithError(
                await RegistrationModeRefusal.ReasonAsync(scopeReader, command.Id, mode, cancellationToken));
        }

        return output
            .WithData(new SetScopeRegistrationModeCommandOutput
            {
                Id = scope.PublicId,
                Name = scope.Name,
                Description = scope.Description,
                GoogleSignInEnabled = scope.GoogleSignInEnabled,
                RegistrationMode = scope.RegistrationMode,
                EmailVerificationUrl = scope.EmailVerificationUrl,
                PasswordResetUrl = scope.PasswordResetUrl,
                RegistrationInvitationUrl = scope.RegistrationInvitationUrl,
                SenderAddress = scope.EmailSenderAddress,
                SenderName = scope.EmailSenderName,
                OwnerIds = ownerIds,
                CreatedAt = scope.CreatedAt,
                UpdatedAt = scope.UpdatedAt
            })
            .WithMessage(ScopeMessages.RegistrationModeUpdatedSuccessfully);
    }
}
