using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="EndComplimentaryPlanCommand" /> (UC-80): the account's free plan ends now and its grace
///     period starts, on the plan it had. An account with no free plan is refused (ruling 4), so a paid plan is never
///     ended here.
/// </summary>
public class EndComplimentaryPlanCommandHandler(
    IAsyncRepository<CustomerAccount, long> accounts,
    CustomerAccountViews views,
    BillingOptions billing,
    TimeProvider clock)
    : ICommandHandlerAsync<EndComplimentaryPlanCommand, CustomerAccountCommandOutput>
{
    public async Task<DataOutput<CustomerAccountCommandOutput?>> HandleAsync(
        EndComplimentaryPlanCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<CustomerAccountCommandOutput?>.New;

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

        if (!account.IsComplimentary)
        {
            return output.WithError(CustomerAccountMessages.NoComplimentaryPlan);
        }

        // FR-BI-20: the plan is kept and the account has its grace period to choose another.
        var now = clock.GetUtcNow().UtcDateTime;
        account.EndGrant(now, billing.GracePeriod);
        account.UpdatedAt = now;

        var update = await accounts.UpdateAsync(account, cancellationToken);

        if (!update.Success)
        {
            return output.WithErrors(update.Errors);
        }

        return output
            .WithData(CustomerAccountCommandOutputs.Of((await views.ByIdAsync(account.Id, cancellationToken))!))
            .WithMessage(CustomerAccountMessages.ComplimentaryEnded);
    }
}
