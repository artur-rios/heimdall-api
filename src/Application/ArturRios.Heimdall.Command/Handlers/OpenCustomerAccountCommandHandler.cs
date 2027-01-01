using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Heimdall.Shared.Time;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="OpenCustomerAccountCommand" /> (UC-80): a System Admin opens an account for a live Scope
///     Admin who has none — on a free plan when one is named, without a plan otherwise. A second account for the
///     same person is refused here; the one-to-one index stands behind it.
/// </summary>
/// <remarks>
///     <para>
///         <b>Under the lock every deletion of a person takes first</b> (#411). The opening runs in one
///         transaction that first takes the System Admin set's lock (<see cref="IInvariantLocks.LockAsync" />) and
///         reads the person under it. A person's logical deletion, hard deletion and suspension for erasure
///         (UC-09, UC-10, UC-42 and the anonymisation pass's retry) take that lock before they read which accounts
///         the person holds (<see cref="LockedPerson" />), whatever the person's role, so the opening and each of
///         them run one after the other. A deletion that follows the opening finds the account and treats it as
///         any account of the person's; an opening that follows a deletion reads the person deleted or gone and
///         answers AF-80a, "Person not found."; and of two openings for one person the second answers AF-80b.
///     </para>
///     <para>
///         Without it the opening read the person and then inserted, and a deletion that ran in between, or had
///         already looked for the person's accounts, never saw the account: a logical deletion or an erasure left
///         it in force, on its free plan, to a person deleted or erased, where the deletion takes a holder's
///         account off its plan (FR-BI-07), and a hard deletion left it with no holder and no scope, which nothing
///         removes, or had the opening answered for the foreign key it broke.
///     </para>
///     <para>
///         <b>Where the lock stands in the order</b> (<see cref="IInvariantLocks" />, #260). It is the only lock
///         the opening waits for, and it holds nothing then. It takes no scope's lock, and a deletion that waits
///         for the set holding the locks of the person's scopes is asked for none of them. After it come the
///         read, the insert and the read of the account for the answer. The insert's foreign keys ask for the
///         plan's row, which nothing deletes, and for the person's, which only a deletion holding the set deletes;
///         the account it inserts is a row no other transaction can see. The account is read for the answer before
///         the commit: after it, a deletion that waited may already have removed the account with its holder.
///     </para>
/// </remarks>
public class OpenCustomerAccountCommandHandler(
    IValidator<OpenCustomerAccountCommand> validator,
    IAsyncReadOnlyRepository<Person, long> personReader,
    IAsyncRepository<CustomerAccount, long> accountWriter,
    CustomerAccountViews views,
    IWriteTransactions transactions,
    IInvariantLocks locks)
    : ICommandHandlerAsync<OpenCustomerAccountCommand, CustomerAccountCommandOutput>
{
    public async Task<DataOutput<CustomerAccountCommandOutput?>> HandleAsync(
        OpenCustomerAccountCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<CustomerAccountCommandOutput?>.New;
        var validation = await validator.ValidateAsync(command, cancellationToken);

        if (!validation.IsValid)
        {
            return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
        }

        // Leaving this block by any return before the commit rolls back, and ends the lock: a refusal writes nothing.
        await using var transaction = await transactions.BeginAsync();

        // First, and holding nothing: the lock a deletion of the person holds from before it reads their accounts
        // until it commits (LockedPerson), so the two never run side by side (#411).
        await locks.LockAsync([], systemAdmins: true);

        // AF-80a and AF-80b, as the person stands under the lock: deleted or gone if their deletion was waited for.
        var person = await personReader.Query()
            .Where(x => x.PublicId == command.PersonId && !x.IsDeleted)
            .Select(x => new { x.Id, x.RoleId, HasAccount = x.CustomerAccount != null })
            .FirstOrDefaultAsync(cancellationToken);

        if (person is null)
        {
            return output.WithError(PersonMessages.PersonNotFound);
        }

        if (person.RoleId != (long)Roles.ScopeAdmin)
        {
            return output.WithError(CustomerAccountMessages.PersonNotScopeAdmin);
        }

        if (person.HasAccount)
        {
            return output.WithError(CustomerAccountMessages.AccountAlreadyExists);
        }

        var now = DateTime.UtcNow;
        var planId = command.Plan is null ? (long?)null : Plan.SeededIds[command.Plan];
        var account = new CustomerAccount
        {
            PersonId = person.Id,
            PlanId = planId,
            Status = planId is null ? CustomerAccountStatuses.NoPlan : CustomerAccountStatuses.Active,
            IsComplimentary = planId is not null,
            ComplimentaryUntil = planId is null || command.Until is not { } until ? null : UtcInstant.Of(until),
            CreatedAt = now,
            UpdatedAt = now
        };

        var creation = await accountWriter.CreateAsync(account, cancellationToken);

        if (!creation.Success)
        {
            return output.WithErrors(creation.Errors);
        }

        // Read for the answer while the lock is held: once it is let go, a deletion of the person that waited for
        // it may remove the account before this request could read it.
        var opened = CustomerAccountCommandOutputs.Of((await views.ByIdAsync(account.Id, cancellationToken))!);

        await transaction.CommitAsync();

        return output.WithData(opened).WithMessage(CustomerAccountMessages.AccountOpened);
    }
}
