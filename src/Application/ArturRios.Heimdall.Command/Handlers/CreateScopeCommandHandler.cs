using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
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
/// <remarks>
///     <para>
///         <b>A customer's scope is created under their account's lock</b> (#393). The creation opens a
///         transaction, takes the account's row lock first (<see cref="IInvariantLocks.LockCustomerAccountAsync" />)
///         and reads the account, its holder and the plan's count again under it, so it and every writer that
///         decides on the account's holder or scopes run one after the other: a holder's deletion or erasure
///         (UC-09, UC-10, UC-42), the billing pass, the provider's webhook, a grant, a scope's move (UC-82) or
///         hard delete (UC-05). Without it the insert only waited, at its foreign key, for such a writer to
///         commit, and then wrote what had been decided before the wait: a live scope left to a holder
///         logically deleted meanwhile, which that deletion was meant to take with it (FR-BI-07), or a broken
///         foreign key where the holder or the account was gone. A creation that follows such a writer now
///         answers as for the account it finds: AF-01c when the caller no longer holds one, AF-01f or AF-01g
///         when it is no longer in force.
///     </para>
///     <para>
///         <b>Where the lock stands in the order</b> (<see cref="IInvariantLocks" />, #260). It is the first
///         and only lock the creation waits for while holding nothing. It takes no scope's lock and not the System
///         Admin set: the scope it inserts is a row no other transaction can see, so a writer that holds a scope's
///         lock and then asks for the account (UC-05, UC-82, a holder's deletion) never waits for this one on a
///         scope. After the lock come only the inserts, whose foreign keys ask for the account's row, which the
///         creation holds, and for the holder's row, which is deleted only by a transaction that took this
///         account's lock before (UC-10). So the creations under one account run one at a time, and each waits
///         for any other writer of the account; a System Admin's unbilled scope takes no lock.
///     </para>
/// </remarks>
public class CreateScopeCommandHandler(
    IValidator<CreateScopeCommand> validator,
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IAsyncReadOnlyRepository<Person, long> personReader,
    IAsyncRepository<Scope, long> scopeWriter,
    IAsyncReadOnlyRepository<CustomerAccount, long> accountReader,
    ICustomerLimits limits,
    IWriteTransactions transactions,
    IInvariantLocks locks)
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
    ///     another scope; the scope is billed to it, owned by the caller alone, and named uniquely within it. All of
    ///     it is decided and written under the account's row lock (#393).
    /// </summary>
    private async Task<DataOutput<CreateScopeCommandOutput?>> CreateForCustomerAsync(
        CreateScopeCommand command, DataOutput<CreateScopeCommandOutput?> output, CancellationToken cancellationToken)
    {
        // Which account to lock. What is decided on is read again under the lock.
        if (await HeldAccountAsync(command.ActingPersonId, accountId: null, cancellationToken) is not { } found)
        {
            return output.WithError(CustomerAccountMessages.NotAccountHolder);
        }

        // Every return before the commit rolls back, and ends the lock.
        await using var transaction = await transactions.BeginAsync();

        // First, and holding nothing: the writers that decide on this account's holder or scopes hold this lock
        // while they do, and a scope inserted beside one of them would be missed by it (#393).
        await locks.LockCustomerAccountAsync(found.Id);

        // AF-01c, as the account stands under its lock: its holder deleted since the read above, logically (UC-09,
        // UC-42) or for good (UC-10), or the account gone with them, the caller holds no account.
        if (await HeldAccountAsync(command.ActingPersonId, found.Id, cancellationToken) is not { } account)
        {
            return output.WithError(CustomerAccountMessages.NotAccountHolder);
        }

        // FR-BI-06, counted under the lock: another creation, or a move to this account (UC-82), has committed its
        // scope or waits for this one, so two of them never both take the plan's last place.
        if (CustomerLimits.OwnerMessage(await limits.CheckNewScopeAsync(account.Id, cancellationToken)) is { } refusal)
        {
            return output.WithError(refusal);
        }

        // AF-01a within the account. A rename to the same name (UC-03) takes no account's lock, so the partial
        // unique index is still the guard under concurrency.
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

        if (!creation.Success)
        {
            return output.WithErrors(creation.Errors);
        }

        await transaction.CommitAsync();

        return Created(output, scope, [command.ActingPersonId]);
    }

    /// <summary>
    ///     The account the person <paramref name="actingPersonId" /> holds while they are not logically deleted, with
    ///     its holder's internal id; <c>null</c> when they hold none, or, given <paramref name="accountId" />, when
    ///     the one they hold is no longer that account. A projection, so the values are the database's as they
    ///     stand now.
    /// </summary>
    private async Task<HeldAccount?> HeldAccountAsync(
        Guid actingPersonId, long? accountId, CancellationToken cancellationToken) =>
        await accountReader.Query()
            .Where(x => x.Person != null && x.Person.PublicId == actingPersonId && !x.Person.IsDeleted)
            .Where(x => accountId == null || x.Id == accountId)
            .Select(x => new HeldAccount(x.Id, x.PersonId!.Value))
            .FirstOrDefaultAsync(cancellationToken);

    private sealed record HeldAccount(long Id, long PersonId);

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
