using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>
///     What a customer's billing commands (UC-76, UC-77) read from the caller: a plan code the system sells and a
///     billing cycle. Both are trimmed and read ignoring case, so the validator and the handler agree on them.
/// </summary>
internal static class BillingChoice
{
    /// <summary>The plan code as the provider is asked for it (trimmed, lowercase), or null when the system sells no such plan.</summary>
    public static string? NormalisePlan(string? plan)
    {
        var code = plan?.Trim().ToLowerInvariant();

        return code is not null && Plan.SeededIds.ContainsKey(code) ? code : null;
    }

    /// <summary>The cycle <paramref name="cycle" /> names, ignoring case, or null for anything but the two.</summary>
    public static BillingCycles? ParseCycle(string? cycle) => cycle?.Trim().ToLowerInvariant() switch
    {
        "monthly" => BillingCycles.Monthly,
        "yearly" => BillingCycles.Yearly,
        _ => null
    };
}
