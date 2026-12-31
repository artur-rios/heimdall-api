using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="RegisterCommand" />, by the scope's registration mode (FR-RI-20). Without an invitation code
///     it is UC-47: validates, confirms the scope is open to self-registration, hashes the password, queues the
///     request and answers; whether the address is free — and so whether a person is created or the existing owner
///     is told of the attempt — is decided afterwards, in <see cref="RegistrationProcessor" />. With a code it is
///     UC-68: the request is decided before it is answered, and a verified <c>User</c> is created with the code
///     spent, through <see cref="IInvitationRedemption" />.
/// </summary>
/// <remarks>
///     <para>
///         Every valid codeless request against an open scope gets the same answer in the same time (AF-47b), so that
///         path reads no person and no Google User. The scope check is on the request path because it says nothing
///         about any address: a closed scope is closed for everyone, and an invite-only one asks everyone for a code
///         (AF-47n).
///     </para>
///     <para>
///         The password is hashed here rather than in the processor so that the queue never holds a
///         plaintext secret, and so that the request path costs one hash for every caller. With a code it is hashed
///         after the code is claimed and before the transaction opens, so no row lock waits on Argon2.
///     </para>
///     <para>
///         A code decides the answer, and naming it discloses nothing: a caller who reaches the conflict (AF-68c)
///         has shown they hold the code mailed to that address, and every failure of the code answers alike
///         (AF-68b), a wrong address charged first (FR-RI-11).
///     </para>
///     <para>
///         <b>Under the scope's lock</b> (#384). The redemption's transaction first locks the scope's row
///         (<see cref="IInvitationRedemption.RedeemAsync" />), and the scope is read again under it before the
///         person is inserted (<see cref="LockedScope" />). So a registration with a code and a deletion of the
///         scope (UC-04, UC-05) run one after the other: a deletion that follows finds the new user among the
///         scope's members, and a registration that follows a deletion answers AF-68a, the code unspent.
///     </para>
/// </remarks>
public class RegisterCommandHandler(
    IValidator<RegisterCommand> validator,
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IRegistrationQueue registrationQueue,
    IAsyncReadOnlyRepository<Person, long> personReader,
    IAsyncReadOnlyRepository<GoogleUser, long> googleUserReader,
    IAsyncRepository<Person, long> personWriter,
    IInvitationRedemption redemption,
    ICustomerLimits limits)
    : ICommandHandlerAsync<RegisterCommand, RegisterCommandOutput>
{
    public async Task<DataOutput<RegisterCommandOutput?>> HandleAsync(
        RegisterCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<RegisterCommandOutput?>.New;

        // AF-47c / AF-68d: malformed input, refused on the request alone.
        var validation = await validator.ValidateAsync(command, cancellationToken);

        if (!validation.IsValid)
        {
            return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
        }

        // AF-47a / AF-68a: missing, deleted and closed scopes answer alike, with or without a code, which is then
        // not looked at.
        var scope = await scopeReader.Query()
            .FirstOrDefaultAsync(x => x.PublicId == command.ScopeId && !x.IsDeleted, cancellationToken);

        if (scope is null || scope.RegistrationMode == RegistrationModes.Closed)
        {
            return output.WithError(AuthMessages.RegistrationUnavailable);
        }

        // A blank code is no code, as a sign-up form with the field left empty sends it.
        if (string.IsNullOrWhiteSpace(command.InvitationCode))
        {
            // AF-47n: an invite-only scope asks for a code.
            return scope.RegistrationMode.OpensSelfRegistration()
                ? await QueueAsync(command, scope, output, cancellationToken)
                : output.WithError(AuthMessages.RegistrationByInvitationOnly);
        }

        // FR-RI-20: a scope that takes no invitations refuses a code rather than dropping into UC-47's flow, which
        // would surprise someone who typed one.
        if (!scope.RegistrationMode.AcceptsInvitations())
        {
            return output.WithError(AuthMessages.InvitationCodeInvalid);
        }

        return await RedeemAsync(command, scope, output, cancellationToken);
    }

    /// <summary>UC-47 steps 4 onward, deferred.</summary>
    private async Task<DataOutput<RegisterCommandOutput?>> QueueAsync(
        RegisterCommand command, Scope scope, DataOutput<RegisterCommandOutput?> output,
        CancellationToken cancellationToken)
    {
        // FR-BI-05: a billed scope whose account has no room takes no request; confirmation checks again.
        if (await limits.CheckNewUserAsync(scope.Id, cancellationToken) != LimitRefusal.None)
        {
            return output.WithError(AuthMessages.ScopeNotAcceptingAccounts);
        }

        var (passwordHash, salt) = await PasswordHashGate.Shared.EncodeWithRandomSaltAsync(command.Password);

        // The result is deliberately ignored: a dropped request must answer exactly as a queued one does.
        registrationQueue.TryEnqueue(new RegistrationRequest(
            command.ScopeId!.Value, command.Name.Trim(), command.Email.Trim(), passwordHash, salt));

        return output
            .WithData(new RegisterCommandOutput())
            .WithMessage(AuthMessages.RegistrationRequested);
    }

    /// <summary>UC-68 steps 4 to 7.</summary>
    private async Task<DataOutput<RegisterCommandOutput?>> RedeemAsync(
        RegisterCommand command, Scope scope, DataOutput<RegisterCommandOutput?> output,
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var address = command.Email.Trim();

        var (invitation, refused) = await redemption.ClaimAsync(
            command.InvitationCode, scope.Id, address, now, RegistrationInvitationKinds.ScopeUser);

        if (invitation is null)
        {
            return output.WithError(Message(refused!.Value));
        }

        var (passwordHash, salt) = await PasswordHashGate.Shared.EncodeWithRandomSaltAsync(command.Password);

        var person = new Person
        {
            Name = command.Name.Trim(),
            Email = address,
            PasswordHash = passwordHash,
            Salt = salt,
            RoleId = (long)Roles.User,
            // The invitation email proved the address (FR-RI-21).
            EmailVerified = true,
            ScopeMembership = new ScopeUser { ScopeId = scope.Id },
            ScopeId = scope.Id
        };

        LegalBasisRecorder.Record(person, scope, now);

        // A store failure other than the unique index is answered as the repository reports it, as UC-06's creates
        // answer theirs; the transaction is rolled back all the same.
        DataOutput<long>? failedCreation = null;
        var limitReached = false;
        var scopeGone = false;

        var failure = await redemption.RedeemAsync(invitation, address, async _ =>
        {
            // AF-68a, as the scope stands under its lock, which the redemption holds by now (#384): deleted or
            // gone since the read above, it takes no user. Nothing is created and the code is not spent.
            if (!await LockedScope.IsLiveAsync(scopeReader, scope.Id, cancellationToken))
            {
                scopeGone = true;

                return (false, null, null);
            }

            // AF-68c, checked inside the transaction; the per-scope unique index is the guard under concurrency.
            if (await AddressTakenAsync(address.ToLowerInvariant(), scope.Id, cancellationToken))
            {
                return (false, null, null);
            }

            // FR-BI-05: refused, the code is not spent.
            if (await limits.CheckNewUserAsync(scope.Id, cancellationToken) != LimitRefusal.None)
            {
                limitReached = true;

                return (false, null, null);
            }

            var creation = await personWriter.CreateAsync(person, cancellationToken);

            if (creation.Success)
            {
                return (true, person.PublicId, null);
            }

            if (!creation.Errors.Contains(RelationalErrors.UniqueViolationMessage))
            {
                failedCreation = creation;
            }

            return (false, null, null);
        }, now);

        if (failedCreation is not null)
        {
            return output.WithErrors(failedCreation.Errors);
        }

        if (scopeGone)
        {
            return output.WithError(AuthMessages.RegistrationUnavailable);
        }

        if (limitReached)
        {
            return output.WithError(AuthMessages.ScopeNotAcceptingAccounts);
        }

        return failure is { } refusal
            ? output.WithError(Message(refusal))
            : output
                .WithData(new RegisterCommandOutput { PersonId = person.PublicId })
                .WithMessage(AuthMessages.AccountCreated);
    }

    /// <summary>
    ///     Held in the scope, as FR-SR-04 and FR-RI-13 compare it: by a live person whose membership is the scope, or
    ///     by a Google User of the scope, deleted or not (FR-GO-07).
    /// </summary>
    private async Task<bool> AddressTakenAsync(string email, long scopeId, CancellationToken cancellationToken) =>
        await personReader.Query().AnyAsync(person =>
            !person.IsDeleted && person.Email.ToLower() == email &&
            person.ScopeMembership != null && person.ScopeMembership.ScopeId == scopeId, cancellationToken) ||
        await googleUserReader.Query().AnyAsync(googleUser =>
            googleUser.ScopeId == scopeId && googleUser.Email.ToLower() == email, cancellationToken);

    private static string Message(RedemptionFailures failure) =>
        failure == RedemptionFailures.AddressTaken
            ? AuthMessages.AddressAlreadyRegistered
            : AuthMessages.InvitationCodeInvalid;
}
