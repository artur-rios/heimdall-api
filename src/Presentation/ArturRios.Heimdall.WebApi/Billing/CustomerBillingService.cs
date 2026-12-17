using ArturRios.Billing;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.WebApi.Retention;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.WebApi.Billing;

/// <summary>
///     Runs <see cref="RunCustomerBillingCommand" /> every hour: it ends free grants, suspends accounts whose grace
///     period is over, deletes the scopes of those suspended past their deletion period, and sends the notices of
///     each (FR-BI-20..24).
/// </summary>
/// <remarks>
///     Scheduled whether billing is on or off, but with billing off each run does nothing (ruling J): the customer
///     can't pay, so the pass holds every account until a provider is configured.
/// </remarks>
public class CustomerBillingService(
    IServiceScopeFactory scopeFactory,
    BillingOptions billing,
    ILogger<CustomerBillingService> logger)
    : ScheduledPassService(scopeFactory, s_interval, logger)
{
    private static readonly TimeSpan s_interval = TimeSpan.FromHours(1);

    public override string PassName => "customer-billing";

    protected override string StartupDescription =>
        $"Customer billing scheduled every {s_interval}, with a grace period of {(int)billing.GracePeriod.TotalDays} " +
        $"days and deletion {(int)billing.DeletionPeriod.TotalDays} days after suspension" +
        (billing.Enabled ? "" : "; billing is off, so it holds every account until a provider is configured");

    protected override async Task<ScheduledPassResult> RunAsync(IServiceProvider scope)
    {
        var mediator = scope.GetRequiredService<CommandMediator>();

        var result = await mediator
            .ExecuteCommandAsync<RunCustomerBillingCommand, RunCustomerBillingCommandOutput>(
                new RunCustomerBillingCommand());

        var counts = result.Data;

        // RowsProcessed counts what the run did: its transitions and the notices it sent. Quiet (below) sums every
        // count instead, failures included, so a run that only failed is still logged, never taken for a quiet one.
        var processed = counts is null
            ? 0
            : counts.GrantsEnded + counts.Suspended + counts.ReturnedToNoPlan + counts.DeletionsCompleted
              + counts.NoticesSent;

        if (!result.Success)
        {
            // The run can fail after committing transitions, and the counts say which: keep them in the line.
            return counts is null
                ? ScheduledPassResult.Failure("Customer billing", result.Errors)
                : ScheduledPassResult.Failure(
                    $"Customer billing ({Describe(counts)})", result.Errors, processed);
        }

        return counts is null || Total(counts) == 0
            ? ScheduledPassResult.Quiet
            : new ScheduledPassResult($"Customer billing ran: {Describe(counts)}", false, processed);
    }

    private static int Total(RunCustomerBillingCommandOutput c) =>
        c.GrantsEnded + c.Suspended + c.ReturnedToNoPlan + c.ScopesDeleted + c.DeletionsCompleted + c.NoticesSent
        + c.NoticeFailures + c.CancelFailures + c.CanceledButRestored + c.AccountsFailed;

    private static string Describe(RunCustomerBillingCommandOutput c) =>
        $"{c.GrantsEnded} grants ended, {c.Suspended} suspended, {c.ReturnedToNoPlan} returned to no plan, " +
        $"{c.ScopesDeleted} scopes deleted, {c.DeletionsCompleted} deletions completed, {c.NoticesSent} notices sent, " +
        $"{c.NoticeFailures} notice failures, {c.CancelFailures} cancel failures, " +
        $"{c.CanceledButRestored} canceled but restored, {c.AccountsFailed} accounts failed";
}
