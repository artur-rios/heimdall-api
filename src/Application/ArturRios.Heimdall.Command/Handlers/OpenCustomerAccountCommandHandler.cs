using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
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
///     same person is refused here, and by the one-to-one index if two requests race.
/// </summary>
public class OpenCustomerAccountCommandHandler(
    IValidator<OpenCustomerAccountCommand> validator,
    IAsyncReadOnlyRepository<Person, long> personReader,
    IAsyncRepository<CustomerAccount, long> accountWriter,
    CustomerAccountViews views)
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

        return output
            .WithData(CustomerAccountCommandOutputs.Of((await views.ByIdAsync(account.Id, cancellationToken))!))
            .WithMessage(CustomerAccountMessages.AccountOpened);
    }
}
