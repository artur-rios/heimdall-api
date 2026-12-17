using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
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
    IAsyncRepository<Scope, long> scopeWriter,
    IAsyncReadOnlyRepository<CustomerAccount, long> accountReader,
    ICustomerLimits limits)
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

        if (command.ActingRole == (int)Roles.ScopeAdmin)
        {
            return await CreateForCustomerAsync(command, output, cancellationToken);
        }

        var ownerIds = command.OwnerIds.Distinct().ToList();

        // Step 3 (AF-01a): the scope name must be unique among unbilled scopes, compared case-insensitively
        // (LOWER() in SQL); a customer's scope takes no name from them (FR-BI-04).
        var nameAlreadyExists = await scopeReader.Query()
            .AnyAsync(x => x.CustomerAccountId == null && x.Name.ToLower() == command.Name.ToLower(),
                cancellationToken);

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
        return Created(output, scope, [.. owners.Select(owner => owner.PublicId)]);
    }

    /// <summary>
    ///     UC-01 for a customer (FR-BI-04, FR-BI-06): the caller must hold an account, which must have room for
    ///     another scope; the scope is billed to it, owned by the caller alone, and named uniquely within it.
    /// </summary>
    private async Task<DataOutput<CreateScopeCommandOutput?>> CreateForCustomerAsync(
        CreateScopeCommand command, DataOutput<CreateScopeCommandOutput?> output, CancellationToken cancellationToken)
    {
        var account = await accountReader.Query()
            .Where(x => x.Person != null && x.Person.PublicId == command.ActingPersonId && !x.Person.IsDeleted)
            .Select(x => new { x.Id, PersonId = x.PersonId!.Value })
            .FirstOrDefaultAsync(cancellationToken);

        if (account is null)
        {
            return output.WithError(CustomerAccountMessages.NotAccountHolder);
        }

        // FR-BI-06. Two requests at once may both pass: the overshoot is accepted (TH-58).
        if (CustomerLimits.OwnerMessage(await limits.CheckNewScopeAsync(account.Id, cancellationToken)) is { } refusal)
        {
            return output.WithError(refusal);
        }

        // AF-01a within the account; the partial unique index is the guard under concurrency.
        if (await scopeReader.Query().AnyAsync(
                x => x.CustomerAccountId == account.Id && x.Name.ToLower() == command.Name.ToLower(),
                cancellationToken))
        {
            return output.WithError(ScopeMessages.NameAlreadyExists);
        }

        var scope = new Scope
        {
            Name = command.Name,
            Description = command.Description,
            CustomerAccountId = account.Id,
            Owners = [new ScopeOwner { PersonId = account.PersonId }]
        };

        var creation = await scopeWriter.CreateAsync(scope, cancellationToken);

        return creation.Success
            ? Created(output, scope, [command.ActingPersonId])
            : output.WithErrors(creation.Errors);
    }

    private static DataOutput<CreateScopeCommandOutput?> Created(
        DataOutput<CreateScopeCommandOutput?> output, Scope scope, List<Guid> ownerIds) =>
        output
            .WithData(new CreateScopeCommandOutput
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
                CreatedAt = scope.CreatedAt
            })
            .WithMessage(ScopeMessages.ScopeCreatedSuccessfully);
}
