using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="CreateScopeCommand" /> (UC-01): validates the request, verifies the scope
///     name is unique and every owner is an existing, non-logically-deleted administrator — a
///     <c>ScopeAdmin</c> or a <c>SystemAdmin</c> (FR-SC-08) — then
///     persists the scope together with a <c>SCOPE_OWNER</c> row for each owner. All failures are
///     returned as errors on the <see cref="DataOutput{T}" /> rather than thrown, using the canonical
///     <see cref="ScopeMessages" /> so the response resolver can pick the matching status code.
/// </summary>
public class CreateScopeCommandHandler(
    IValidator<CreateScopeCommand> validator,
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IAsyncReadOnlyRepository<Person, long> personReader,
    IAsyncRepository<Scope, long> scopeWriter)
    : ICommandHandlerAsync<CreateScopeCommand, CreateScopeCommandOutput>
{
    public async Task<DataOutput<CreateScopeCommandOutput?>> HandleAsync(CreateScopeCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<CreateScopeCommandOutput?>.New;

        // Step 2 (AF-01b): validate input fields.
        var validation = await validator.ValidateAsync(command, cancellationToken);

        if (!validation.IsValid)
        {
            return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
        }

        var ownerIds = command.OwnerIds.Distinct().ToList();

        // Step 3 (AF-01a): the scope name must be unique, compared case-insensitively (LOWER() in SQL).
        var nameAlreadyExists = await scopeReader.Query()
            .AnyAsync(x => x.Name.ToLower() == command.Name.ToLower(), cancellationToken);

        if (nameAlreadyExists)
        {
            output.AddError(ScopeMessages.NameAlreadyExists);
        }

        // Step 4 (AF-01d): every owner must be an existing, non-logically-deleted administrator —
        // a ScopeAdmin, or a SystemAdmin, who may own a scope as well as govern it (FR-SC-08). The
        // roles are identified by their Roles enum values, which DatabaseSeeder writes as the role
        // rows' ids on every startup — the same way every other handler resolves a role.
        var owners = await personReader.Query()
            .Where(x => ownerIds.Contains(x.PublicId) && !x.IsDeleted &&
                        (x.RoleId == (long)Roles.ScopeAdmin || x.RoleId == (long)Roles.SystemAdmin))
            .ToListAsync(cancellationToken);

        if (owners.Count != ownerIds.Count)
        {
            output.AddError(ScopeMessages.OwnerNotValidScopeAdmin);
        }

        if (!output.Success)
        {
            return output;
        }

        // Step 5: create the scope with a SCOPE_OWNER row for each owner (inserted atomically).
        var scope = new Scope
        {
            Name = command.Name,
            Description = command.Description,
            Owners = [.. owners.Select(owner => new ScopeOwner { PersonId = owner.Id })]
        };

        var creation = await scopeWriter.CreateAsync(scope, cancellationToken);

        if (!creation.Success)
        {
            return output.WithErrors(creation.Errors);
        }

        // Step 6: return the created scope.
        return output
            .WithData(new CreateScopeCommandOutput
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
                OwnerIds = [.. owners.Select(owner => owner.PublicId)],
                CreatedAt = scope.CreatedAt
            })
            .WithMessage(ScopeMessages.ScopeCreatedSuccessfully);
    }
}
