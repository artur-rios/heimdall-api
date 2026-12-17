using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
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
///     Handles <see cref="SetScopeEmailLinksCommand" />: the same order of checks as
///     <see cref="SetSelfRegistrationCommandHandler" /> — the links are usable, the scope is live, a
///     Scope Admin actor owns it — then writes <c>EmailVerificationUrl</c> and <c>PasswordResetUrl</c>, and
///     <c>RegistrationInvitationUrl</c> and the scope's sender (FR-SR-16) when the body carried them, and returns the scope. Nothing else on the
///     scope is touched.
/// </summary>
public class SetScopeEmailLinksCommandHandler(
    IValidator<SetScopeEmailLinksCommand> validator,
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IAtomicWrites atomicWrites,
    IScopeOwnershipChecker scopeOwnership,
    IHermesSenderList hermesSenders)
    : ICommandHandlerAsync<SetScopeEmailLinksCommand, SetScopeEmailLinksCommandOutput>
{
    public async Task<DataOutput<SetScopeEmailLinksCommandOutput?>> HandleAsync(
        SetScopeEmailLinksCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<SetScopeEmailLinksCommandOutput?>.New;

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

        var senderAddress = command.SenderAddressSpecified ? Normalised(command.SenderAddress) : null;
        var senderName = command.SenderNameSpecified ? Normalised(command.SenderName) : null;
        var addressChanges = command.SenderAddressSpecified &&
                             !string.Equals(senderAddress, scope.EmailSenderAddress, StringComparison.OrdinalIgnoreCase);
        var nameChanges = command.SenderNameSpecified && senderName != scope.EmailSenderName;

        // FR-SR-16, TH-71: Hermes lists every address Heimdall may use, first-party applications' included, so a
        // scope's owner — a customer among them — may not choose one; only a System Admin assigns a sender. An
        // owner's client sending the stored sender back unchanged is not refused.
        if ((addressChanges || nameChanges) && command.ActingRole != (int)Roles.SystemAdmin)
        {
            return output.WithError(ScopeMessages.SenderSystemAdminOnly);
        }

        // FR-SR-16: a new address is stored only when Hermes lets Heimdall send from it, and a new name only when
        // Hermes can be reached at all: a Hermes that can't list its senders (one before 1.2.0 among them) would
        // refuse every email that carried it. An unchanged address is not asked about again.
        if ((addressChanges && senderAddress is not null) || (nameChanges && senderName is not null))
        {
            var senders = await hermesSenders.ListAsync(cancellationToken);

            if (senders.State == HermesSendersState.Unavailable)
            {
                return output.WithError(ScopeMessages.EmailServiceUnreachable);
            }

            if (addressChanges && senderAddress is not null && senders.State == HermesSendersState.Listed &&
                !senders.Addresses.Contains(senderAddress, StringComparer.OrdinalIgnoreCase))
            {
                return output.WithError(ScopeMessages.SenderNotListed);
            }
        }

        var ownerIds = await scopeReader.Query()
            .Where(x => x.PublicId == command.Id)
            .SelectMany(x => x.Owners.Select(owner => owner.Person.PublicId))
            .ToListAsync(cancellationToken);

        // The links alone, and only while the scope is not deleted (#205), as UC-24 writes its flag: one
        // deleted since the read above is answered as one deleted before it. The invitation link is written
        // only when the body carried it, so an older client's request leaves it as stored (FR-SR-10).
        if (!await atomicWrites.TrySetEmailLinksAsync(scope, Normalised(command.EmailVerificationUrl),
                Normalised(command.PasswordResetUrl), Normalised(command.RegistrationInvitationUrl),
                command.RegistrationInvitationUrlSpecified, DateTime.UtcNow, senderAddress,
                addressChanges, senderName, nameChanges))
        {
            return output.WithError(ScopeMessages.ScopeNotFound);
        }

        return output
            .WithData(new SetScopeEmailLinksCommandOutput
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
            .WithMessage(ScopeMessages.EmailLinksUpdatedSuccessfully);
    }

    // An empty or blank link, sender address or sender name is stored as "none", so the senders have one way to read it.
    private static string? Normalised(string? url) => string.IsNullOrWhiteSpace(url) ? null : url.Trim();
}
