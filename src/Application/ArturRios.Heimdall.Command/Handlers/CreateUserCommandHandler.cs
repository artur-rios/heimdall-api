using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Data.Relational.Core.Repositories;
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
using Microsoft.Extensions.Logging;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="CreateUserCommand" /> (UC-06 path a): validates input, verifies the target
///     scope exists and is active (AF-06b), enforces scope ownership for a Scope Admin actor (AF-06e),
///     checks the email is unique among the scope's Users (AF-06a), then creates a <c>User</c> with a
///     <c>SCOPE_USER</c> row and issues a verification token. A System Admin actor bypasses the
///     ownership check.
/// </summary>
/// <remarks>
///     <b>Under the scope's lock</b> (#384). The person is inserted in a transaction that first locks the scope's
///     row and reads the scope again under it (<see cref="LockedScope" />), so the creation and a deletion of the
///     scope (UC-04, UC-05) run one after the other: a deletion that follows finds the new user among the scope's
///     members, and a creation that follows a deletion answers AF-06b. The transaction is opened after the
///     password is hashed, so the lock never waits on Argon2, and the verification email is issued once it has
///     committed.
/// </remarks>
public class CreateUserCommandHandler(
    IValidator<CreateUserCommand> validator,
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IAsyncReadOnlyRepository<Person, long> personReader,
    IAsyncReadOnlyRepository<GoogleUser, long> googleUserReader,
    IAsyncRepository<Person, long> personWriter,
    IScopeOwnershipChecker scopeOwnership,
    IEmailVerificationService emailVerification,
    ICustomerLimits limits,
    IWriteTransactions transactions,
    IInvariantLocks locks,
    ILogger<CreateUserCommandHandler> logger)
    : ICommandHandlerAsync<CreateUserCommand, CreatePersonCommandOutput>
{
    public async Task<DataOutput<CreatePersonCommandOutput?>> HandleAsync(CreateUserCommand command, CancellationToken cancellationToken = default)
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

        // AF-06a: a User's email must be unique among the scope's Users, compared case-insensitively
        // (LOWER() in SQL). Trimmed first, here and where it is stored: sign-in and recovery match the
        // stored address exactly, case aside, so surrounding whitespace would make it unreachable.
        var address = command.Email.Trim();
        var email = address.ToLowerInvariant();

        var emailTaken = await personReader.Query().AnyAsync(person =>
            !person.IsDeleted && person.Email.ToLower() == email &&
            person.ScopeMembership != null && person.ScopeMembership.ScopeId == scope.Id, cancellationToken);

        if (emailTaken)
        {
            return output.WithError(PersonMessages.EmailAlreadyExists);
        }

        // FR-GO-07: the scope's address space is shared with its Google Users, so the second half of
        // the rule is a second read — the same pair GoogleSignInCommandHandler makes before signing a
        // Google account up, in the other order. Without it the rule held in one direction only: a
        // Google sign-up was refused an address a User held, while a User could still be created on
        // an address a Google User held, leaving one scope with two identities for one address.
        var takenByGoogleUser = await googleUserReader.Query()
            .AnyAsync(googleUser => googleUser.ScopeId == scope.Id && googleUser.Email.ToLower() == email, cancellationToken);

        if (takenByGoogleUser)
        {
            return output.WithError(PersonMessages.EmailAlreadyExists);
        }

        // FR-BI-05: a billed scope's account must have room for one more user. Two requests at once may both pass:
        // the overshoot is accepted (TH-58).
        if (CustomerLimits.OwnerMessage(await limits.CheckNewUserAsync(scope.Id, cancellationToken)) is { } refusal)
        {
            return output.WithError(refusal);
        }

        // Create the User with its SCOPE_USER membership row.
        var (passwordHash, salt) = await PasswordHashGate.Shared.EncodeWithRandomSaltAsync(command.Password);

        var newPerson = new Person
        {
            Name = command.Name,
            Email = address,
            PasswordHash = passwordHash,
            Salt = salt,
            RoleId = (long)Roles.User,
            ScopeMembership = new ScopeUser { ScopeId = scope.Id },
            // Kept in step with the membership row above; see Person.ScopeId for why the scope is
            // carried here as well. It is what the per-scope uniqueness index is written over.
            ScopeId = scope.Id
        };

        // NFR-23: the basis the tenant declares for its own users, or contract performance.
        LegalBasisRecorder.Record(newPerson, scope, DateTime.UtcNow);

        // Every return before the commit rolls back. Opened after the hash, so no lock waits on Argon2.
        await using (var transaction = await transactions.BeginAsync())
        {
            // AF-06b, as the scope stands under its lock (#384): a deletion of the scope (UC-04, UC-05) holds
            // that lock while it marks or removes the members it found, and a person inserted beside it would
            // be missed. Deleted or gone since the read above, the scope takes no user.
            if (!await LockedScope.LockLiveAsync(locks, scopeReader, scope.Id, cancellationToken))
            {
                return output.WithError(PersonMessages.ScopeNotFound);
            }

            var creation = await personWriter.CreateAsync(newPerson, cancellationToken);

            if (!creation.Success)
            {
                // The per-scope uniqueness index refusing the insert means another request took the
                // address between this handler's check above and this write — the race the index exists
                // to catch. It is the same conflict AF-06a describes, so it is reported as AF-06a rather
                // than as a persistence failure: a caller who lost the race should not be able to tell
                // they lost a race, only that the address is taken.
                if (creation.Errors.Contains(RelationalErrors.UniqueViolationMessage))
                {
                    return output.WithError(PersonMessages.EmailAlreadyExists);
                }

                return output.WithErrors(creation.Errors);
            }

            await transaction.CommitAsync();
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
                Role = (int)Roles.User,
                EmailVerified = newPerson.EmailVerified,
                ScopeId = scope.PublicId,
                CreatedAt = newPerson.CreatedAt
            })
            .WithMessage(PersonMessages.PersonCreatedSuccessfully);
    }
}
