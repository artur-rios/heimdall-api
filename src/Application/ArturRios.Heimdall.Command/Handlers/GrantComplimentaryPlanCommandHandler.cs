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
///     Handles <see cref="GrantComplimentaryPlanCommand" /> (UC-81): the account is put on the named plan for free,
///     until the date given or with no end, whatever it had before.
/// </summary>
public class GrantComplimentaryPlanCommandHandler(
    IValidator<GrantComplimentaryPlanCommand> validator,
    IAsyncRepository<CustomerAccount, long> accounts,
    CustomerAccountViews views)
    : ICommandHandlerAsync<GrantComplimentaryPlanCommand, CustomerAccountCommandOutput>
{
    public async Task<DataOutput<CustomerAccountCommandOutput?>> HandleAsync(
        GrantComplimentaryPlanCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<CustomerAccountCommandOutput?>.New;
        var validation = await validator.ValidateAsync(command, cancellationToken);

        if (!validation.IsValid)
        {
            return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
        }

        var account = await accounts.Query().FirstOrDefaultAsync(x => x.PublicId == command.AccountId, cancellationToken);

        if (account is null)
        {
            return output.WithError(CustomerAccountMessages.AccountNotFound);
        }

        // AF-80c: an account without a holder is never in force; its scopes are moved instead (UC-82).
        if (account.PersonId is null)
        {
            return output.WithError(CustomerAccountMessages.AccountHolderless);
        }

        account.Status = CustomerAccountStatuses.Active;
        account.PlanId = Plan.SeededIds[command.Plan!];
        account.IsComplimentary = true;
        account.ComplimentaryUntil = command.Until;
        account.UpdatedAt = DateTime.UtcNow;

        var update = await accounts.UpdateAsync(account, cancellationToken);

        if (!update.Success)
        {
            return output.WithErrors(update.Errors);
        }

        return output
            .WithData(CustomerAccountCommandOutputs.Of((await views.ByIdAsync(account.Id, cancellationToken))!))
            .WithMessage(CustomerAccountMessages.ComplimentaryGranted);
    }
}
