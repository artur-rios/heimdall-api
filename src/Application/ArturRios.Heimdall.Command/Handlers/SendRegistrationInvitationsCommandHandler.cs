using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Input.Validation;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Heimdall.Shared.Time;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="SendRegistrationInvitationsCommand" /> (UC-64, FR-RI-12 to FR-RI-15): validates the
///     request's bounds (AF-64a to AF-64c); for a scope, finds it live (AF-64d) and checks a Scope Admin actor owns
///     it (AF-64e) — Heimdall's System Admin requirement is the controller's; confirms the target's mode accepts
///     invitations (AF-64f); then decides each distinct address in the order given: <c>Invalid</c>,
///     <c>AlreadyRegistered</c>, <c>CoolingDown</c>, or <c>Sent</c>, which stores a new invitation with the
///     address's earlier code revoked and emails the code.
/// </summary>
/// <remarks>
///     Each invitation is stored by <see cref="IRegistrationInvitations.OpenAsync" /> in a transaction of its own,
///     so one address's failure never undoes another's code that was already mailed. The entries of the audit
///     trail (FR-RI-15) are the output's, through <see cref="Auditing.IAuditedSideEffects" />.
/// </remarks>
public class SendRegistrationInvitationsCommandHandler(
    IValidator<SendRegistrationInvitationsCommand> validator,
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IAsyncReadOnlyRepository<SystemSettings, long> settingsReader,
    IAsyncReadOnlyRepository<Person, long> personReader,
    IAsyncReadOnlyRepository<GoogleUser, long> googleUserReader,
    IAsyncReadOnlyRepository<RegistrationInvitation, long> invitationReader,
    IScopeOwnershipChecker scopeOwnership,
    IApplicationActorChecker applications,
    IRegistrationInvitations invitations,
    IRegistrationInvitationSender sender,
    IWaitingList waitingList,
    AdminEmailOptions adminEmail)
    : ICommandHandlerAsync<SendRegistrationInvitationsCommand, SendRegistrationInvitationsCommandOutput>
{
    private const string HeimdallName = "Heimdall";
    private const string UnnamedInviter = "An administrator";

    public async Task<DataOutput<SendRegistrationInvitationsCommandOutput?>> HandleAsync(
        SendRegistrationInvitationsCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<SendRegistrationInvitationsCommandOutput?>.New;

        // AF-64a to AF-64c: nothing is sent when the request itself is out of bounds.
        var validation = await validator.ValidateAsync(command, cancellationToken);

        if (!validation.IsValid)
        {
            return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
        }

        Scope? scope = null;
        RegistrationModes mode;
        Inviter inviter;

        if (command.ActingApplication is { } principal)
        {
            // FR-AP-18: an application acts on its own scope alone, and only with the permission (UC-83). Its token
            // is checked live in place of AF-64d, AF-64e and AF-64q: a scope deleted or suspended since makes the
            // token no longer honoured, so the application learns nothing it did not know.
            if (command.ScopeId is not { } applicationScopeId)
            {
                return output.WithError(ApplicationTokenMessages.TokenNotAccepted);
            }

            var check = await applications.CheckInvitationsAsync(principal, applicationScopeId, cancellationToken);

            if (check.Application is not { } application)
            {
                return output.WithError(check.Access == ApplicationActorAccess.Forbidden
                    ? RegistrationInvitationMessages.ApplicationMayNotInvite
                    : ApplicationTokenMessages.TokenNotAccepted);
            }

            scope = await scopeReader.Query()
                .FirstOrDefaultAsync(x => x.Id == application.ScopeId && !x.IsDeleted, cancellationToken);

            if (scope is null)
            {
                // Deleted between the check and this read.
                return output.WithError(ApplicationTokenMessages.TokenNotAccepted);
            }

            mode = scope.RegistrationMode;
            inviter = new Inviter(null, application.Id, application.Name);
        }
        else if (command.ScopeId is { } scopeId)
        {
            // AF-64d, then AF-64e, in FR-RI-04's order: a stranger learns nothing about a scope that is gone.
            scope = await scopeReader.Query()
                .FirstOrDefaultAsync(x => x.PublicId == scopeId && !x.IsDeleted, cancellationToken);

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

            mode = scope.RegistrationMode;
            inviter = await PersonInviterAsync(command.ActingPersonId, cancellationToken);
        }
        else
        {
            // The migration writes the row and a check constraint keeps it the only one, so its absence is a
            // damaged installation rather than a request to answer.
            var settings = await settingsReader.Query()
                               .FirstOrDefaultAsync(x => x.Id == SystemSettings.SingletonId, cancellationToken)
                           ?? throw new InvalidOperationException("The system settings row is missing.");

            mode = settings.RegistrationMode;
            inviter = await PersonInviterAsync(command.ActingPersonId, cancellationToken);
        }

        // AF-64f (FR-RI-02).
        if (!mode.AcceptsInvitations())
        {
            return output.WithError(RegistrationInvitationMessages.InvitationsNotAccepted);
        }

        // FR-RI-25: validation has made sure there is a kind, and a free plan only on a customer's invitation.
        var terms = new InvitationTerms(
            command.TargetKind()!.Value,
            command.ComplimentaryPlan is { } plan ? Plan.SeededIds[plan.Trim()] : null,
            command.ComplimentaryUntil is { } until ? UtcInstant.Of(until) : null);
        var now = DateTime.UtcNow;
        var lifetime = TimeSpan.FromSeconds(
            command.LifetimeInSeconds ?? SendRegistrationInvitationsCommand.DefaultLifetimeInSeconds);
        var results = new List<InvitationSendResult>();

        // One address after another, each email sent before the next is looked at, inside the request: a send
        // of 50 waits on up to 50 emails in turn, and a Hermes that hangs holds the request open — each email up
        // to the Hermes client's 25-second timeout, so about 21 minutes for 50 at worst. Deliberately not
        // parallel or queued: the 50-address cap bounds the wait, the account-creation rate limit bounds how many
        // such requests an actor makes, and the answer can say what happened to each address. The operations
        // document says so.
        // FR-RI-27: validated, so a known delivery; Caller only for an application.
        var delivery = command.TargetDelivery() ?? RegistrationInvitationDeliveries.Email;

        foreach (var email in command.DistinctEmails())
        {
            results.Add(await SendOneAsync(email, scope, terms, inviter, now, lifetime, delivery, cancellationToken));
        }

        return output
            .WithData(new SendRegistrationInvitationsCommandOutput { Results = results })
            .WithMessage(RegistrationInvitationMessages.InvitationsProcessed);
    }

    /// <summary>UC-64 step 5 and 6 for one address (FR-RI-13): only a <c>Sent</c> one changes anything.</summary>
    private async Task<InvitationSendResult> SendOneAsync(
        string email, Scope? scope, InvitationTerms terms, Inviter inviter, DateTime now, TimeSpan lifetime,
        RegistrationInvitationDeliveries delivery, CancellationToken cancellationToken)
    {
        if (!PersonFieldRules.IsPersonEmail(email))
        {
            return Refused(InvitationSendOutcomes.Invalid);
        }

        var address = email.ToLowerInvariant();

        if (await TakenAsync(address, scope, cancellationToken))
        {
            return Refused(InvitationSendOutcomes.AlreadyRegistered);
        }

        // AF-64i: the cooldown bounds how often one target mails one address. It counts any invitation created in
        // the window, one revoked or ended since included, so the earlier code keeps working unless it was
        // revoked or has ended; a revoked address can be invited again once the cooldown passes.
        // FR-RI-28: with Caller delivery nothing is mailed, so there is nothing to cool down, and a code given to the
        // caller does not hold back a later email either.
        var scopeId = scope?.Id;
        var since = now - adminEmail.Cooldown;
        var mailed = delivery == RegistrationInvitationDeliveries.Email;

        if (mailed && await invitationReader.Query().AnyAsync(
                x => x.ScopeId == scopeId && x.Email.ToLower() == address && x.CreatedAt > since &&
                     x.Delivery == RegistrationInvitationDeliveries.Email, cancellationToken))
        {
            return Refused(InvitationSendOutcomes.CoolingDown);
        }

        // FR-RI-09: the code exists only in the email, or in the one answer to the application (FR-RI-28); the
        // invitation holds its digest.
        var code = InvitationCode.New();
        var invitation = await invitations.OpenAsync(scopeId, email, code.Hash, inviter.PersonId, now, now + lifetime,
            terms.Kind, terms.ComplimentaryPlanId, terms.ComplimentaryUntil, inviter.ApplicationId, delivery);

        // FR-RI-28: the calling application mails the code itself; it is answered once, below, and goes nowhere else.
        if (!mailed)
        {
            return new InvitationSendResult(email, InvitationSendOutcomes.Sent, invitation.PublicId, invitation.ExpiresAt,
                code.Display);
        }

        // AF-64j: the sender logs a failed delivery and never throws, so the invitation stands as Sent.
        await sender.SendAsync(new RegistrationInvitationEmail(
            email, code.Display, scope?.Name ?? HeimdallName, inviter.Name ?? UnnamedInviter, invitation.ExpiresAt,
            scope?.PublicId, scope?.RegistrationInvitationUrl, terms.Kind, scope?.EmailSender()));

        // FR-RI-25: the waiting list shows who has been invited to become a customer, so nobody is invited twice.
        if (terms.Kind == RegistrationInvitationKinds.Customer)
        {
            await waitingList.MarkInvitedAsync(email, now);
        }

        return new InvitationSendResult(email, InvitationSendOutcomes.Sent, invitation.PublicId, invitation.ExpiresAt);

        InvitationSendResult Refused(InvitationSendOutcomes outcome) => new(email, outcome, null, null);
    }

    /// <summary>
    ///     Whether <paramref name="address" /> (lower-cased) is already held in the target (FR-RI-13): in a scope by
    ///     a live person whose membership is the scope or by a Google User of the scope, as FR-SR-04 compares them;
    ///     in Heimdall by a live <c>ScopeAdmin</c> or <c>SystemAdmin</c>, as <see cref="CreateAdminCommandHandler" />
    ///     does (FR-PE-09).
    /// </summary>
    /// <remarks>
    ///     A Google User blocks its address whether or not it is deleted (FR-GO-07), as it does for UC-47.
    /// </remarks>
    private async Task<bool> TakenAsync(string address, Scope? scope, CancellationToken cancellationToken)
    {
        if (scope is null)
        {
            return await personReader.Query().AnyAsync(person =>
                !person.IsDeleted && person.Email.ToLower() == address &&
                (person.RoleId == (long)Roles.SystemAdmin || person.RoleId == (long)Roles.ScopeAdmin),
                cancellationToken);
        }

        return await personReader.Query().AnyAsync(person =>
                   !person.IsDeleted && person.Email.ToLower() == address &&
                   person.ScopeMembership != null && person.ScopeMembership.ScopeId == scope.Id, cancellationToken)
               || await googleUserReader.Query().AnyAsync(googleUser =>
                   googleUser.ScopeId == scope.Id && googleUser.Email.ToLower() == address, cancellationToken);
    }

    /// <summary>The acting person as the invitations' sender; their name, when they are still on record, signs the email.</summary>
    private async Task<Inviter> PersonInviterAsync(Guid actingPersonId, CancellationToken cancellationToken)
    {
        var person = await personReader.Query()
            .FirstOrDefaultAsync(x => x.PublicId == actingPersonId, cancellationToken);

        return new Inviter(person?.Id, null, person?.Name);
    }

    /// <summary>
    ///     Who sends one request's invitations (FR-RI-26): a person, or an application with its own token, never
    ///     both; <see cref="Name" /> signs the email.
    /// </summary>
    private sealed record Inviter(long? PersonId, long? ApplicationId, string? Name);

    /// <summary>What every invitation of one request is (FR-RI-25).</summary>
    private sealed record InvitationTerms(
        RegistrationInvitationKinds Kind, long? ComplimentaryPlanId, DateTime? ComplimentaryUntil);
}
