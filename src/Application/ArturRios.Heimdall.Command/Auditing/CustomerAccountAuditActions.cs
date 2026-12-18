using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Services;

namespace ArturRios.Heimdall.Command.Auditing;

/// <summary>
///     The customer account events no command of their own names (NFR-09): a change of status a payment provider's
///     event made (UC-79), and the checkout a System Admin forgot (UC-84), each recorded as its own entry with the
///     account's public id as target.
/// </summary>
public static class CustomerAccountAuditActions
{
    public const string StatusChangedPrefix = "CustomerAccountStatusChanged:";

    public const string PendingCheckoutForgottenPrefix = "PendingCheckoutForgotten:";

    /// <summary>
    ///     <c>CustomerAccountStatusChanged:&lt;old&gt;-&gt;&lt;new&gt;</c>, each status in camelCase as the API writes
    ///     it, e.g. <c>CustomerAccountStatusChanged:active-&gt;pastDue</c>.
    /// </summary>
    public static string StatusChanged(CustomerAccountStatuses from, CustomerAccountStatuses to) =>
        $"{StatusChangedPrefix}{CustomerAccountViews.Name(from)}->{CustomerAccountViews.Name(to)}";

    /// <summary>
    ///     <c>PendingCheckoutForgotten:&lt;checkoutId&gt;</c>: the provider's id of the checkout forgotten (UC-84), so the
    ///     trail says which one, for the operator to find at the provider. At most 64 characters (FR-BI-25).
    /// </summary>
    public static string PendingCheckoutForgotten(string checkoutId) => $"{PendingCheckoutForgottenPrefix}{checkoutId}";
}
