using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Services;

namespace ArturRios.Heimdall.Command.Auditing;

/// <summary>
///     The customer account events no command of their own names (NFR-09): a change of status a payment provider's
///     event made (UC-79), recorded as its own entry with the account's public id as target.
/// </summary>
public static class CustomerAccountAuditActions
{
    public const string StatusChangedPrefix = "CustomerAccountStatusChanged:";

    /// <summary>
    ///     <c>CustomerAccountStatusChanged:&lt;old&gt;-&gt;&lt;new&gt;</c>, each status in camelCase as the API writes
    ///     it, e.g. <c>CustomerAccountStatusChanged:active-&gt;pastDue</c>.
    /// </summary>
    public static string StatusChanged(CustomerAccountStatuses from, CustomerAccountStatuses to) =>
        $"{StatusChangedPrefix}{CustomerAccountViews.Name(from)}->{CustomerAccountViews.Name(to)}";
}
