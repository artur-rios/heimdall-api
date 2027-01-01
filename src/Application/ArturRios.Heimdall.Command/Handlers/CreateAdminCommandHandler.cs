using ArturRios.Data.Relational.Core.Interfaces;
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
using Microsoft.Extensions.Logging;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="CreateAdminCommand" /> (UC-06 path b): validates the request, verifies the
///     email is unique among admin persons system-wide (AF-06a), hashes the password, and creates a
///     <c>ScopeAdmin</c>/<c>SystemAdmin</c> with no scope association, then issues a verification
///     token. AF-06c (non-System-Admin) is enforced by the controller's role requirement.
/// </summary>
public class CreateAdminCommandHandler(
    IValidator<CreateAdminCommand> validator,
    IAsyncReadOnlyRepository<Person, long> personReader,
    IAsyncRepository<Person, long> personWriter,
    IEmailVerificationService emailVerification,
    ILogger<CreateAdminCommandHandler> logger)
    : ICommandHandlerAsync<CreateAdminCommand, CreatePersonCommandOutput>
{
    public async Task<DataOutput<CreatePersonCommandOutput?>> HandleAsync(CreateAdminCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<CreatePersonCommandOutput?>.New;

        // AF-06d: validate input shape.
        var validation = await validator.ValidateAsync(command, cancellationToken);

        if (!validation.IsValid)
        {
            return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
        }

        // AF-06a: admin emails are unique system-wide, compared case-insensitively (LOWER() in SQL).
        // Trimmed first, here and where it is stored: sign-in and recovery match the stored address
        // exactly, case aside, so surrounding whitespace would make it unreachable.
        var address = command.Email.Trim();
        var email = address.ToLowerInvariant();

        var emailTaken = await personReader.Query().AnyAsync(person =>
            !person.IsDeleted && person.Email.ToLower() == email &&
            (person.RoleId == (long)Roles.SystemAdmin || person.RoleId == (long)Roles.ScopeAdmin), cancellationToken);

        if (emailTaken)
        {
            return output.WithError(PersonMessages.EmailAlreadyExists);
        }

        // Create the admin person with no SCOPE_OWNER/SCOPE_USER row.
        var (passwordHash, salt) = await PasswordHashGate.Shared.EncodeWithRandomSaltAsync(command.Password);

        var newPerson = new Person
        {
            Name = command.Name,
            Email = address,
            PasswordHash = passwordHash,
            Salt = salt,
            RoleId = command.Role
        };

        // NFR-23. No scope: an administrator exists to operate Heimdall itself, which is Heimdall's
        // own purpose rather than a tenant's, so the deployment default applies.
        LegalBasisRecorder.Record(newPerson, scope: null, DateTime.UtcNow);

        var creation = await personWriter.CreateAsync(newPerson, cancellationToken);

        if (!creation.Success)
        {
            return output.WithErrors(creation.Errors);
        }

        // FR-EV-01/02: issue and send the verification token. The person is stored by now and stands: a link that
        // could not be stored is not mailed, and is logged there, not answered (#394).
        await NewPersonVerificationLink.IssueAsync(emailVerification, newPerson, logger);

        return output
            .WithData(new CreatePersonCommandOutput
            {
                Id = newPerson.PublicId,
                Name = newPerson.Name,
                Email = newPerson.Email,
                Role = command.Role,
                EmailVerified = newPerson.EmailVerified,
                CreatedAt = newPerson.CreatedAt
            })
            .WithMessage(PersonMessages.PersonCreatedSuccessfully);
    }
}
