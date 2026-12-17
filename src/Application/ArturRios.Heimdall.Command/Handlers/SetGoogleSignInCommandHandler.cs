using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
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
///     Handles <see cref="SetGoogleSignInCommand" /> (UC-24, FR-GO-01/FR-GO-02): validates that the
///     request said which value to set (AF-24c), verifies the target scope exists and is active (AF-24a),
///     enforces scope ownership for a Scope Admin actor (AF-24b), then writes the scope's
///     <c>GoogleSignInEnabled</c> flag and returns the updated scope. Enabling it on a <c>Closed</c>
///     scope is refused with a 409 (FR-RI-03) rather than opening the scope's registration for it. A
///     System Admin actor bypasses the ownership check. All failures are returned as errors on the
///     <see cref="DataOutput{T}" /> rather than thrown, using the canonical <see cref="ScopeMessages" />
///     so the response resolver can pick the matching status code.
/// </summary>
public class SetGoogleSignInCommandHandler(
    IValidator<SetGoogleSignInCommand> validator,
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IAtomicWrites atomicWrites,
    IScopeOwnershipChecker scopeOwnership)
    : ICommandHandlerAsync<SetGoogleSignInCommand, SetGoogleSignInCommandOutput>
{
    public async Task<DataOutput<SetGoogleSignInCommandOutput?>> HandleAsync(SetGoogleSignInCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<SetGoogleSignInCommandOutput?>.New;

        // AF-24c (UC-24 step 2, NFR-10): the request must state which value to set. Enabled is
        // nullable precisely so this check is possible — a plain bool would bind a body omitting the
        // field to false, turning a malformed request into the destructive half of the toggle.
        var validation = await validator.ValidateAsync(command, cancellationToken);

        if (!validation.IsValid)
        {
            return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
        }

        // AF-24a (UC-24 step 3): the target scope must exist and not be logically deleted — the
        // alternative flow names both conditions as one outcome, so the filter answers for both.
        var scope = await scopeReader.Query()
            .FirstOrDefaultAsync(x => x.PublicId == command.Id && !x.IsDeleted, cancellationToken);

        if (scope is null)
        {
            return output.WithError(ScopeMessages.ScopeNotFound);
        }

        // AF-24b (UC-24 step 4): a Scope Admin actor may only act on a scope they own; a System Admin
        // bypasses. Checked before anything is written, so a refused caller leaves no trace.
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

        // Owner PublicIds for the response. A projection over the navigation (no Include needed),
        // which EF translates to a join and the in-memory fake evaluates directly.
        var ownerIds = await scopeReader.Query()
            .Where(x => x.PublicId == command.Id)
            .SelectMany(x => x.Owners.Select(owner => owner.Person.PublicId))
            .ToListAsync(cancellationToken);

        // UC-24 step 5: write the flag and stamp UpdatedAt (no DB trigger maintains it). PUT is
        // idempotent by contract and UC-24 defines no alternative flow for a request that asks for the
        // value the scope already holds. The flag alone, and only while the scope is not deleted (#205): a
        // save of the copy read above would write the scope's other columns back as read — its name, the
        // other settings, and the deletion flag, reviving a scope deleted since. Enabling also requires
        // the scope not to be Closed (FR-RI-03), checked by the same write so a close landing after the
        // read above cannot slip past it.
        if (!await atomicWrites.TrySetGoogleSignInAsync(scope, command.Enabled!.Value, DateTime.UtcNow))
        {
            // The write says only that a condition failed: a re-read tells a scope deleted since (AF-24a)
            // from a Closed one. Turning Google off has no mode condition, so it can only mean the former.
            var stillLive = await scopeReader.Query()
                .AnyAsync(x => x.PublicId == command.Id && !x.IsDeleted, cancellationToken);

            return output.WithError(stillLive && command.Enabled.Value
                ? ScopeMessages.GoogleSignInRequiresOpenRegistration
                : ScopeMessages.ScopeNotFound);
        }

        // UC-24 step 6: return the updated scope.
        return output
            .WithData(new SetGoogleSignInCommandOutput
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
            .WithMessage(ScopeMessages.GoogleSignInUpdatedSuccessfully);
    }
}
