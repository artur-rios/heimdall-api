using ArturRios.Data.Relational.Core.Interfaces;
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
using Microsoft.Extensions.Logging;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="CreateScopeOwnerCommand" /> (UC-06 path c, FR-SC-12): validates input,
///     verifies the target scope exists and is active (AF-06b), enforces scope ownership for a Scope
///     Admin actor (AF-06e), checks the email is unique among admin persons system-wide (AF-06a), then
///     creates a <c>ScopeAdmin</c> with a <c>SCOPE_OWNER</c> row making them a co-owner, and issues a
///     verification token. A System Admin actor bypasses the ownership check.
/// </summary>
public class CreateScopeOwnerCommandHandler(
    IValidator<CreateScopeOwnerCommand> validator,
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IAsyncReadOnlyRepository<Person, long> personReader,
    IAsyncRepository<Person, long> personWriter,
    IScopeOwnershipChecker scopeOwnership,
    IEmailVerificationService emailVerification,
    ILogger<CreateScopeOwnerCommandHandler> logger)
    : ICommandHandlerAsync<CreateScopeOwnerCommand, CreatePersonCommandOutput>
{
    public async Task<DataOutput<CreatePersonCommandOutput?>> HandleAsync(CreateScopeOwnerCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<CreatePersonCommandOutput?>.New;

        // AF-06d: validate input shape.
        var validation = await validator.ValidateAsync(command, cancellationToken);

        if (!validation.IsValid)
        {
            return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
        }

        // AF-06b: the target scope must exist and not be logically deleted.
        var scope = await scopeReader.Query()
            .FirstOrDefaultAsync(x => x.PublicId == command.ScopeId && !x.IsDeleted, cancellationToken);

        if (scope is null)
        {
            return output.WithError(PersonMessages.ScopeNotFound);
        }

        // AF-06e: a Scope Admin actor may only act on a scope they own; a System Admin bypasses.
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
                : PersonMessages.NotScopeOwner);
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

        // Create the ScopeAdmin with a SCOPE_OWNER row linking them to the scope as a co-owner.
        var (passwordHash, salt) = await PasswordHashGate.Shared.EncodeWithRandomSaltAsync(command.Password);

        var newPerson = new Person
        {
            Name = command.Name,
            Email = address,
            PasswordHash = passwordHash,
            Salt = salt,
            RoleId = (long)Roles.ScopeAdmin,
            ScopeOwnerships = [new ScopeOwner { ScopeId = scope.Id }]
        };

        // NFR-23: recorded against the scope they will own.
        LegalBasisRecorder.Record(newPerson, scope, DateTime.UtcNow);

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
                Role = (int)Roles.ScopeAdmin,
                EmailVerified = newPerson.EmailVerified,
                ScopeId = scope.PublicId,
                CreatedAt = newPerson.CreatedAt
            })
            .WithMessage(PersonMessages.PersonCreatedSuccessfully);
    }
}
