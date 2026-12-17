using ArturRios.Billing;
using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="OpenBillingPortalCommand" /> (UC-78): asks the payment provider for a portal session for the
///     caller's own customer and answers its address. The account is read, never written, and is served whatever its
///     status: an overdue or suspended customer must be able to fix their payment. The address is a session
///     credential, so it is never logged.
/// </summary>
public class OpenBillingPortalCommandHandler(
    IAsyncReadOnlyRepository<CustomerAccount, long> accountReader,
    BillingOptions billing,
    IBillingProvider provider,
    ILogger<OpenBillingPortalCommandHandler> logger)
    : ICommandHandlerAsync<OpenBillingPortalCommand, BillingPortalCommandOutput>
{
    public async Task<DataOutput<BillingPortalCommandOutput?>> HandleAsync(
        OpenBillingPortalCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<BillingPortalCommandOutput?>.New;

        // AF-78c: billing off is answered before anything is read or asked.
        if (!billing.Enabled)
        {
            return output.WithError(CustomerAccountMessages.BillingUnavailable);
        }

        var account = await accountReader.Query().AsNoTracking()
            .Where(x => x.Person != null && x.Person.PublicId == command.ActingPersonId)
            .FirstOrDefaultAsync(cancellationToken);

        if (account is null)
        {
            return output.WithError(CustomerAccountMessages.NoCustomerAccount);
        }

        // AF-78b: nothing was ever paid, so the provider knows no customer; nor does it know one another provider gave.
        if (account.BillingCustomerIdAt(provider.Name) is not { } customerId)
        {
            return output.WithError(CustomerAccountMessages.NoBillingCustomer);
        }

        var result = await provider.CreatePortalSessionAsync(
            customerId, account.BillingSubscriptionIdAt(provider.Name), cancellationToken);

        if (result.Outcome != BillingOutcomes.Ok || result.Value is null)
        {
            if (result.Outcome == BillingOutcomes.Rejected)
            {
                // Only the provider's error code is logged: never its body, nor any address.
                logger.LogWarning("The payment provider refused a portal session: {ErrorCode}.", result.ErrorCode);
            }

            return output.WithError(CustomerAccountMessages.BillingUnavailable);
        }

        return output.WithData(new BillingPortalCommandOutput { Id = account.PublicId, Url = result.Value.AbsoluteUri });
    }
}
