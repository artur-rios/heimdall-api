using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="SetSelfRegistrationCommand" /> (UC-47 toggle, FR-SR-02): the same order of
///     checks as <see cref="SetGoogleSignInCommandHandler" /> — the value is stated, the scope is live,
///     a Scope Admin actor owns it — then writes the mode the boolean stands for (<c>true</c>
///     <c>OpenWithoutInvites</c>, <c>false</c> <c>Closed</c>) and returns the scope.
/// </summary>
public class SetSelfRegistrationCommandHandler(
    IValidator<SetSelfRegistrationCommand> validator,
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IAtomicWrites atomicWrites,
    IScopeOwnershipChecker scopeOwnership)
    : ICommandHandlerAsync<SetSelfRegistrationCommand, SetSelfRegistrationCommandOutput>
{
    public async Task<DataOutput<SetSelfRegistrationCommandOutput?>> HandleAsync(
        SetSelfRegistrationCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<SetSelfRegistrationCommandOutput?>.New;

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

        if (!await scopeOwnership.ActorMayManageScopeAsync(command.ActingRole, command.ActingPersonId, scope.Id, cancellationToken))
        {
            return output.WithError(ScopeMessages.NotScopeOwner);
        }

        var ownerIds = await scopeReader.Query()
            .Where(x => x.PublicId == command.Id)
            .SelectMany(x => x.Owners.Select(owner => owner.Person.PublicId))
            .ToListAsync(cancellationToken);

        // FR-SR-02: the boolean is the older clients' view of the mode — true opens the scope without
        // invitations, false closes it. The mode alone, and only while the scope is not deleted (#205), as
        // UC-24 writes its own: one deleted since the read above is answered as one deleted before it.
        var mode = command.Enabled!.Value ? RegistrationModes.OpenWithoutInvites : RegistrationModes.Closed;

        if (!await atomicWrites.TrySetRegistrationModeAsync(scope, mode, DateTime.UtcNow))
        {
            return output.WithError(ScopeMessages.ScopeNotFound);
        }

        return output
            .WithData(new SetSelfRegistrationCommandOutput
            {
                Id = scope.PublicId,
                Name = scope.Name,
                Description = scope.Description,
                GoogleSignInEnabled = scope.GoogleSignInEnabled,
                SelfRegistrationEnabled = scope.RegistrationMode.OpensSelfRegistration(),
                RegistrationMode = scope.RegistrationMode,
                EmailVerificationUrl = scope.EmailVerificationUrl,
                PasswordResetUrl = scope.PasswordResetUrl,
                RegistrationInvitationUrl = scope.RegistrationInvitationUrl,
                OwnerIds = ownerIds,
                CreatedAt = scope.CreatedAt,
                UpdatedAt = scope.UpdatedAt
            })
            .WithMessage(ScopeMessages.SelfRegistrationUpdatedSuccessfully);
    }
}
