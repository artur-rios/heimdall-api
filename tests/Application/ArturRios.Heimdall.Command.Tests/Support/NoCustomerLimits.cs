using ArturRios.Heimdall.Shared.Services;

namespace ArturRios.Heimdall.Command.Tests.Support;

/// <summary>An <see cref="ICustomerLimits" /> that never refuses: every scope unbilled, as before customer accounts.</summary>
public sealed class NoCustomerLimits : ICustomerLimits
{
    public static NoCustomerLimits Instance { get; } = new();

    public Task<LimitRefusal> CheckNewUserAsync(long scopeId, CancellationToken cancellationToken = default) =>
        Task.FromResult(LimitRefusal.None);

    public Task<LimitRefusal> CheckNewScopeAsync(long customerAccountId, CancellationToken cancellationToken = default) =>
        Task.FromResult(LimitRefusal.None);

    public Task<CustomerUsage> UsageAsync(long customerAccountId, CancellationToken cancellationToken = default) =>
        Task.FromResult(new CustomerUsage(0, 0));
}
