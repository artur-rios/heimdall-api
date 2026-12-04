using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="RegisterCustomerCommand" /> (UC-74, FR-BI-03): validates the request (AF-74d), refuses while
///     Heimdall is <c>Closed</c> (AF-74a), claims a customer code for this address (AF-74b), and in one transaction
///     creates a verified <c>ScopeAdmin</c> with no scope and their customer account, spends the code and deletes the
///     address's waiting-list entry, unless a live administrator holds the address (AF-74c).
/// </summary>
/// <remarks>
///     It runs as <see cref="RegisterAdminCommandHandler" /> does; only the role, the account and the waiting-list entry
///     differ. The account is <c>Active</c> on the invitation's free plan when it carries one, <c>NoPlan</c> otherwise.
/// </remarks>
public class RegisterCustomerCommandHandler(
    IValidator<RegisterCustomerCommand> validator,
    IAsyncReadOnlyRepository<SystemSettings, long> settingsReader,
    IAsyncReadOnlyRepository<Person, long> personReader,
    IAsyncRepository<Person, long> personWriter,
    IAsyncRepository<CustomerAccount, long> accountWriter,
    IWaitingList waitingList,
    IInvitationRedemption redemption)
    : ICommandHandlerAsync<RegisterCustomerCommand, RegisterCustomerCommandOutput>
{
    public async Task<DataOutput<RegisterCustomerCommandOutput?>> HandleAsync(
        RegisterCustomerCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<RegisterCustomerCommandOutput?>.New;

        // AF-74d.
        var validation = await validator.ValidateAsync(command, cancellationToken);

        if (!validation.IsValid)
        {
            return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
        }

        // AF-74a: the code is not looked at.
        var settings = await settingsReader.Query()
                           .FirstOrDefaultAsync(x => x.Id == SystemSettings.SingletonId, cancellationToken)
                       ?? throw new InvalidOperationException("The system settings row is missing.");

        if (!settings.RegistrationMode.AcceptsInvitations())
        {
            return output.WithError(AuthMessages.AdminRegistrationClosed);
        }

        var now = DateTime.UtcNow;
        var address = command.Email.Trim();

        // AF-74b: only a customer's code; another kind's is refused before its address is compared (FR-RI-25).
        var (invitation, refused) = await redemption.ClaimAsync(
            command.InvitationCode, scopeId: null, address, now, RegistrationInvitationKinds.Customer);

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
            RoleId = (long)Roles.ScopeAdmin,
            // The invitation email proved the address (FR-RI-21).
            EmailVerified = true
        };

        // NFR-23. No scope yet: the deployment default applies.
        LegalBasisRecorder.Record(person, scope: null, now);

        DataOutput<long>? failedCreation = null;

        var failure = await redemption.RedeemAsync(invitation, address, async _ =>
        {
            // AF-74c, checked inside the transaction; the partial unique index is the guard under concurrency.
            if (await AdministratorHoldsAsync(address.ToLowerInvariant(), cancellationToken))
            {
                return (false, null, null);
            }

            var creation = await personWriter.CreateAsync(person, cancellationToken);

            if (!creation.Success)
            {
                if (!creation.Errors.Contains(RelationalErrors.UniqueViolationMessage))
                {
                    failedCreation = creation;
                }

                return (false, null, null);
            }

            // FR-BI-03: the free plan the invitation carries, or none until the customer subscribes.
            var granted = invitation.ComplimentaryPlanId is not null;
            var account = new CustomerAccount
            {
                PersonId = person.Id,
                PlanId = invitation.ComplimentaryPlanId,
                Status = granted ? CustomerAccountStatuses.Active : CustomerAccountStatuses.NoPlan,
                IsComplimentary = granted,
                ComplimentaryUntil = invitation.ComplimentaryUntil,
                CreatedAt = now,
                UpdatedAt = now
            };
            var accountCreation = await accountWriter.CreateAsync(account, cancellationToken);

            if (!accountCreation.Success)
            {
                failedCreation = accountCreation;

                return (false, null, null);
            }

            // The waiting-list entry has served its purpose (UC-74 step 6).
            await waitingList.DeleteByEmailAsync(address);

            return (true, person.PublicId, null);
        }, now);

        if (failedCreation is not null)
        {
            return output.WithErrors(failedCreation.Errors);
        }

        return failure is { } refusal
            ? output.WithError(Message(refusal))
            : output
                .WithData(new RegisterCustomerCommandOutput { PersonId = person.PublicId })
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
