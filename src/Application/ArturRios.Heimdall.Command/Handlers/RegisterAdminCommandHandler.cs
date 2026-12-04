using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="RegisterAdminCommand" /> (UC-69, FR-RI-22): validates the request with UC-06 path b's rules
///     (AF-69d), refuses while Heimdall is <c>Closed</c> (AF-69a), claims a Heimdall code for this address (AF-69b),
///     and creates a verified <c>SystemAdmin</c> with no scope, its legal basis recorded, with the code spent in the
///     same transaction, unless a live administrator holds the address (AF-69c).
/// </summary>
/// <remarks>
///     A Heimdall code makes its holder a System Admin, so it is bound to one address with five wrong-address attempts
///     (FR-RI-11), and the endpoint is rate-limited with the other anonymous authentication endpoints. The address is
///     unique among administrators as UC-06 path b holds it (AF-06a, FR-PE-09): the check runs inside the transaction,
///     and the partial unique index over live administrators' addresses is the guard under concurrency.
/// </remarks>
public class RegisterAdminCommandHandler(
    IValidator<RegisterAdminCommand> validator,
    IAsyncReadOnlyRepository<SystemSettings, long> settingsReader,
    IAsyncReadOnlyRepository<Person, long> personReader,
    IAsyncRepository<Person, long> personWriter,
    IInvitationRedemption redemption)
    : ICommandHandlerAsync<RegisterAdminCommand, RegisterAdminCommandOutput>
{
    public async Task<DataOutput<RegisterAdminCommandOutput?>> HandleAsync(
        RegisterAdminCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<RegisterAdminCommandOutput?>.New;

        // AF-69d: malformed input, refused on the request alone.
        var validation = await validator.ValidateAsync(command, cancellationToken);

        if (!validation.IsValid)
        {
            return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
        }

        // AF-69a: the code is not looked at. The migration writes the row and a check constraint keeps it the only
        // one, so its absence is a damaged installation rather than a request to answer.
        var settings = await settingsReader.Query()
                           .FirstOrDefaultAsync(x => x.Id == SystemSettings.SingletonId, cancellationToken)
                       ?? throw new InvalidOperationException("The system settings row is missing.");

        if (!settings.RegistrationMode.AcceptsInvitations())
        {
            return output.WithError(AuthMessages.AdminRegistrationClosed);
        }

        var now = DateTime.UtcNow;
        var address = command.Email.Trim();

        // AF-69b: a missing code answers as any other invalid one.
        var (invitation, refused) = await redemption.ClaimAsync(
            command.InvitationCode, scopeId: null, address, now, RegistrationInvitationKinds.SystemAdmin);

        if (invitation is null)
        {
            return output.WithError(Message(refused!.Value));
        }

        var (passwordHash, salt) = await PasswordHashGate.Shared.EncodeWithRandomSaltAsync(command.Password);

        // No SCOPE_OWNER or SCOPE_USER row: an administrator has no scope association at creation (UC-06 path b).
        var person = new Person
        {
            Name = command.Name.Trim(),
            Email = address,
            PasswordHash = passwordHash,
            Salt = salt,
            RoleId = (long)Roles.SystemAdmin,
            // The invitation email proved the address (FR-RI-21).
            EmailVerified = true
        };

        // NFR-23. No scope: an administrator exists to operate Heimdall itself, so the deployment default applies.
        LegalBasisRecorder.Record(person, scope: null, now);

        // A store failure other than the unique index is answered as the repository reports it, as UC-06 path b
        // answers it; the transaction is rolled back all the same.
        DataOutput<long>? failedCreation = null;

        var failure = await redemption.RedeemAsync(invitation, address, async _ =>
        {
            // AF-69c, checked inside the transaction; the partial unique index over live administrators' addresses
            // is the guard under concurrency.
            if (await AdministratorHoldsAsync(address.ToLowerInvariant(), cancellationToken))
            {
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

        return failure is { } refusal
            ? output.WithError(Message(refusal))
            : output
                .WithData(new RegisterAdminCommandOutput { PersonId = person.PublicId })
                .WithMessage(AuthMessages.AccountCreated);
    }

    /// <summary>AF-06a's rule: a live <c>ScopeAdmin</c> or <c>SystemAdmin</c> holds the address, case aside.</summary>
    private Task<bool> AdministratorHoldsAsync(string email, CancellationToken cancellationToken) =>
        personReader.Query().AnyAsync(person =>
            !person.IsDeleted && person.Email.ToLower() == email &&
            (person.RoleId == (long)Roles.SystemAdmin || person.RoleId == (long)Roles.ScopeAdmin), cancellationToken);

    private static string Message(RedemptionFailures failure) =>
        failure == RedemptionFailures.AddressTaken
            ? AuthMessages.AddressAlreadyRegistered
            : AuthMessages.InvitationCodeInvalid;
}
