using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="MoveScopeToCustomerAccountCommand" /> (UC-82): a frozen scope — its account's holder gone,
///     logically deleted or suspended for erasure (<see cref="CustomerAccount.Frozen" />) — is billed to the account
///     of one of its live owners, if that account has room for it and no scope of the same name; the account it
///     leaves is deleted if it is holderless and left with no scope. The route admits System Admins only.
/// </summary>
/// <remarks>
///     <para>
///         The whole move runs under the scope's lock, in one transaction. The scope is billed by a targeted write that
///         holds only while it is still billed to the account it was read with, so a move or deletion that landed since
///         answers as it would have a moment later.
///     </para>
///     <para>
///         <b>The accounts are locked too</b>, after the scope (scope rows first, then accounts, as every writer
///         takes them), and both in ascending id order: the account the scope leaves, whose holder decides whether it is frozen and which
///         is deleted if left empty, and the target, whose state and limits decide the move. The billing pass, the
///         provider's webhook and a grant change an account under the same lock, so the move checks each as the last of
///         them committed it, and never bills a scope to an account suspended or deleted meanwhile. Every other writer
///         holds one account's lock, or takes several in the same ascending order (a holder's hard deletion, UC-10), so
///         no two of them wait on each other's account.
///     </para>
/// </remarks>
public class MoveScopeToCustomerAccountCommandHandler(
    IValidator<MoveScopeToCustomerAccountCommand> validator,
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IAsyncReadOnlyRepository<CustomerAccount, long> accountReader,
    IAtomicWrites atomicWrites,
    ICustomerLimits limits,
    ICustomerScopeCascade customerCascade,
    IWriteTransactions transactions,
    IInvariantLocks locks)
    : ICommandHandlerAsync<MoveScopeToCustomerAccountCommand, MoveScopeToCustomerAccountCommandOutput>
{
    public async Task<DataOutput<MoveScopeToCustomerAccountCommandOutput?>> HandleAsync(
        MoveScopeToCustomerAccountCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<MoveScopeToCustomerAccountCommandOutput?>.New;

        var validation = await validator.ValidateAsync(command, cancellationToken);

        if (!validation.IsValid)
        {
            return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
        }

        var scopeId = await scopeReader.Query()
            .Where(x => x.PublicId == command.ScopeId && !x.IsDeleted)
            .Select(x => (long?)x.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (scopeId is null)
        {
            return output.WithError(ScopeMessages.ScopeNotFound);
        }

        await using var transaction = await transactions.BeginAsync();
        await locks.LockAsync([scopeId.Value]);

        // Read again under the lock.
        var scope = await scopeReader.Query()
            .FirstOrDefaultAsync(x => x.Id == scopeId && !x.IsDeleted, cancellationToken);

        if (scope is null)
        {
            return output.WithError(ScopeMessages.ScopeNotFound);
        }

        if (scope.CustomerAccountId is not { } sourceId)
        {
            return output.WithError(CustomerAccountMessages.ScopeNotBilled);
        }

        var targetId = await accountReader.Query()
            .Where(x => x.PublicId == command.AccountId)
            .Select(x => (long?)x.Id)
            .FirstOrDefaultAsync(cancellationToken);

        // The two accounts' rows, in ascending id order, after the scope's.
        foreach (var accountId in new[] { sourceId, targetId }.OfType<long>().Distinct().Order())
        {
            await locks.LockCustomerAccountAsync(accountId);
        }

        // AF-82b: only a frozen scope moves; while its account has its holder, the scope is theirs to pay for.
        if (!await accountReader.Query().Where(x => x.Id == sourceId).AnyAsync(CustomerAccount.Frozen, cancellationToken))
        {
            return output.WithError(CustomerAccountMessages.ScopeNotFrozen);
        }

        // Read under its lock.
        var target = await accountReader.Query()
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == targetId, cancellationToken);

        if (target is null)
        {
            return output.WithError(CustomerAccountMessages.AccountNotFound);
        }

        // Already billed there: nothing to move.
        if (target.Id == sourceId)
        {
            return Moved(output, scope, target);
        }

        var holderOwnsIt = target.PersonId is { } holderId &&
                           await scopeReader.Query().AnyAsync(x => x.Id == scope.Id &&
                               x.Owners.Any(owner => owner.PersonId == holderId && !owner.Person.IsDeleted),
                               cancellationToken);

        if (!holderOwnsIt)
        {
            return output.WithError(CustomerAccountMessages.HolderNotAnOwner);
        }

        if (CustomerLimits.OwnerMessage(await limits.CheckNewScopeAsync(target.Id, cancellationToken)) is { } refusal)
        {
            return output.WithError(refusal);
        }

        var name = scope.Name.ToLowerInvariant();

        // A logically deleted scope's name still counts within its account, as ux_scope_billed_name has it.
        if (await scopeReader.Query().AnyAsync(x => x.CustomerAccountId == target.Id &&
                                                    x.Name.ToLower() == name, cancellationToken))
        {
            return output.WithError(ScopeMessages.NameAlreadyExists);
        }

        if (!await atomicWrites.TryMoveScopeToAccountAsync(scope, sourceId, target.Id, DateTime.UtcNow))
        {
            return output.WithError(ScopeMessages.ScopeNotFound);
        }

        // If the delete of the account left empty fails, the move is rolled back with it and answered as the failed
        // write it is.
        var orphan = await customerCascade.DeleteIfOrphanedAsync(sourceId);

        if (orphan.Failed)
        {
            return output.WithErrors(orphan.Errors);
        }

        await transaction.CommitAsync();

        return Moved(output, scope, target);
    }

    private static DataOutput<MoveScopeToCustomerAccountCommandOutput?> Moved(
        DataOutput<MoveScopeToCustomerAccountCommandOutput?> output, Scope scope, CustomerAccount target) =>
        output.WithData(new MoveScopeToCustomerAccountCommandOutput
        {
            Id = scope.PublicId,
            Name = scope.Name,
            CustomerAccountId = target.PublicId
        })
            .WithMessage(CustomerAccountMessages.ScopeMoved);
}
