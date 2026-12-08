using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="RunCustomerBillingCommand" /> (FR-BI-20): one run of the customer billing pass. Its steps,
///     in order, each on at most <see cref="BatchSize" /> accounts, oldest due first:
///     <list type="number">
///         <item>grants ended: a free grant whose end has come starts its grace period (FR-BI-24);</item>
///         <item>grace ended: the subscription is canceled, then the account suspended, or returned to <c>NoPlan</c>
///             when it is billed for no scope (FR-BI-21);</item>
///         <item>the deletion of a suspended account's scopes (FR-BI-23);</item>
///         <item>the grace stage's notices (FR-BI-20);</item>
///         <item>the suspension stage's notices and "your plan is full" (FR-BI-20).</item>
///     </list>
///     Steps 3 and 5 are stage 2c's Task 7.
/// </summary>
/// <remarks>
///     <para>
///         <b>Every transition is its own transaction.</b> Lock the account's row, read it again, check the step's
///         condition again, change it, save, commit. An account restored meanwhile — an <i>active</i> event from the
///         provider, a grant — is read as restored and left alone, and the provider's webhook, which takes the same
///         row lock, waits only for the write, never for the pass.
///     </para>
///     <para>
///         <b>Cancel first, write second</b> (ruling 4). The provider's cancel is the one call made outside the
///         transaction, before the row lock: the lock is never held across a network call, so a payment recovered
///         during the cancel is applied, and the write that follows then reads the account restored. The call is
///         made under a claim (<see cref="ICustomerBillingClaims" />), so of two instances running the pass at once
///         only one cancels and suspends an account; the other skips it.
///     </para>
///     <para>
///         <b>Failures.</b> An account whose step throws is logged at Error, counted, and skipped; one whose
///         subscription couldn't be canceled stays <c>PastDue</c> and is counted; one restored after the provider
///         canceled its subscription is logged at Error and counted (ruling G). Each fails the run, with the
///         output still set, while the other accounts' work stays committed (ruling 9) and audited. A notice is
///         recorded before it is sent and only sent when this run recorded it; a failed send is counted, not
///         retried, and doesn't fail the run.
///     </para>
/// </remarks>
public class RunCustomerBillingCommandHandler(
    IAsyncRepository<CustomerAccount, long> accounts,
    IAsyncReadOnlyRepository<Scope, long> scopes,
    IAsyncReadOnlyRepository<CustomerNotice, long> recordedNotices,
    IWriteTransactions transactions,
    IInvariantLocks locks,
    ICustomerBillingClaims claims,
    ICustomerNotices notices,
    ICustomerNoticeSender noticeSender,
    IBillingProvider billingProvider,
    BillingOptions billing,
    TimeProvider clock,
    ILogger<RunCustomerBillingCommandHandler> logger)
    : ICommandHandlerAsync<RunCustomerBillingCommand, RunCustomerBillingCommandOutput>
{
    /// <summary>The most accounts one step of one run takes (ruling 9).</summary>
    public const int BatchSize = 100;

    private static readonly TimeSpan s_sevenDays = TimeSpan.FromDays(7);
    private static readonly TimeSpan s_twoDays = TimeSpan.FromDays(2);

    public async Task<DataOutput<RunCustomerBillingCommandOutput?>> HandleAsync(
        RunCustomerBillingCommand command, CancellationToken cancellationToken = default)
    {
        // To the microsecond PostgreSQL keeps, so a date written now and read back as a notice's cycle key is the
        // same value.
        var now = Microseconds(clock.GetUtcNow().UtcDateTime);
        var result = new RunCustomerBillingCommandOutput();
        var stepFailed = false;

        stepFailed |= !await StepAsync("grants ended", () => EndGrantsAsync(result, now, cancellationToken));
        stepFailed |= !await StepAsync("grace ended", () => EndGracesAsync(result, now, cancellationToken));
        stepFailed |= !await StepAsync("grace notices", () => SendGraceNoticesAsync(result, now, cancellationToken));

        var output = DataOutput<RunCustomerBillingCommandOutput?>.New
            .WithData(result)
            .WithMessage(CustomerBillingMessages.PassRan);

        List<string> errors = [];

        if (result.CancelFailures > 0)
        {
            errors.Add(CustomerBillingMessages.CancelFailed);
        }

        if (result.CanceledButRestored > 0)
        {
            errors.Add(CustomerBillingMessages.CanceledButRestored);
        }

        if (result.AccountsFailed > 0 || stepFailed)
        {
            errors.Add(CustomerBillingMessages.StepFailed);
        }

        return errors.Count > 0 ? output.WithErrors(errors) : output;
    }

    /// <summary>Step 1 (FR-BI-24): a free grant whose end has come starts a whole grace period from now.</summary>
    private async Task EndGrantsAsync(RunCustomerBillingCommandOutput result, DateTime now, CancellationToken ct)
    {
        var due = await accounts.Query().AsNoTracking()
            .Where(x => x.Status == CustomerAccountStatuses.Active && x.IsComplimentary && x.ComplimentaryUntil <= now)
            .OrderBy(x => x.ComplimentaryUntil).ThenBy(x => x.Id)
            .Select(x => new DueAccount(x.Id, x.PublicId))
            .Take(BatchSize)
            .ToListAsync(ct);

        foreach (var account in due)
        {
            await ForAccountAsync(result, "grants ended", account, () => EndGrantAsync(result, account.Id, now, ct));
        }
    }

    private async Task EndGrantAsync(RunCustomerBillingCommandOutput result, long accountId, DateTime now, CancellationToken ct)
    {
        await using var transaction = await transactions.BeginAsync();
        await locks.LockCustomerAccountAsync(accountId);

        var account = await ReadAsync(accountId, ct);

        // A grant renewed or ended by a System Admin since the batch was read is no longer due.
        if (account is not { Status: CustomerAccountStatuses.Active, IsComplimentary: true }
            || account.ComplimentaryUntil > now)
        {
            return;
        }

        var from = account.Status;

        // Dated from now, not from the grant's end (ruling 2): a grant that lapsed before this stage still gets a
        // whole grace period.
        account.EndGrant(now, billing.GracePeriod);
        await SaveAsync(account, now, ct);
        await transaction.CommitAsync();

        result.GrantsEnded++;
        result.Record(account.PublicId, from, account.Status);
    }

    /// <summary>
    ///     Step 2 (FR-BI-21): a grace period that has ended. The subscription is canceled at the provider first; the
    ///     account is then suspended, or returned to <c>NoPlan</c> when it is billed for no scope.
    /// </summary>
    private async Task EndGracesAsync(RunCustomerBillingCommandOutput result, DateTime now, CancellationToken ct)
    {
        var due = await accounts.Query().AsNoTracking()
            .Where(x => x.Status == CustomerAccountStatuses.PastDue && x.GraceEndsAt <= now)
            .OrderBy(x => x.GraceEndsAt).ThenBy(x => x.Id)
            .Select(x => new DueAccount(x.Id, x.PublicId))
            .Take(BatchSize)
            .ToListAsync(ct);

        foreach (var account in due)
        {
            await ForAccountAsync(result, "grace ended", account, () => EndGraceAsync(result, account, now, ct));
        }
    }

    private async Task EndGraceAsync(
        RunCustomerBillingCommandOutput result, DueAccount due, DateTime now, CancellationToken ct)
    {
        // Held until the account is done, across the cancel and the write: another instance skips the account.
        await using var claim = await claims.TryClaimAsync(due.Id);

        if (claim is null)
        {
            logger.LogInformation(
                "Account {AccountId}'s grace end is being handled by another run of the billing pass: skipped.",
                due.PublicId);

            return;
        }

        // Read again now that it is claimed: a run that held the claim before may have finished it already.
        var account = await ReadAsync(due.Id, ct);

        if (account is null || !GraceEnded(account, now))
        {
            return;
        }

        var cancel = await CancelSubscriptionAsync(result, account, ct);

        if (!cancel.MayWrite)
        {
            return;
        }

        PendingNotice? notice = null;

        await using (var transaction = await transactions.BeginAsync())
        {
            await locks.LockCustomerAccountAsync(account.Id);

            var locked = await ReadAsync(account.Id, ct);

            if (locked is null || !GraceEnded(locked, now))
            {
                // Restored while its grace end was handled (an active event, or a grant): left as it is.
                if (cancel.Canceled is { } canceled)
                {
                    // Ruling G: the provider canceled the subscription all the same, perhaps the very one just paid
                    // with, and its canceled event will put the account back in grace. The run fails, so the
                    // operator sees it and acts.
                    result.CanceledButRestored++;
                    logger.LogError(
                        "Account {AccountId} was restored while its subscription {SubscriptionId} was being canceled, and {Provider} canceled it: the account is left {Status}, and the operator must act.",
                        due.PublicId, canceled, billing.ConfiguredProviderName(billingProvider), locked?.Status);
                }
                else
                {
                    logger.LogWarning(
                        "Account {AccountId} was restored while its grace end was handled: left {Status}.",
                        due.PublicId, locked?.Status);
                }

                return;
            }

            var from = locked.Status;

            if (await scopes.Query().AnyAsync(x => x.CustomerAccountId == locked.Id, ct))
            {
                // Forgets the subscription too: the provider has ended it, or it is held at a provider no longer
                // configured, which the operator cancels there (FR-BI-18).
                locked.Suspend(now, billing.DeletionPeriod);
                await SaveAsync(locked, now, ct);
                notice = await RecordNoticeAsync(
                    locked, CustomerNoticeKinds.Suspended, locked.SuspendedAt!.Value, locked.DeletionDueAt, now);
                await transaction.CommitAsync();

                result.Suspended++;
            }
            else
            {
                // Ruling 5: nothing is billed, so suspension protects nothing and "your data will be deleted" would be
                // untrue. No notice.
                locked.ReturnToNoPlan();
                locked.BillingSubscriptionId = null;
                await SaveAsync(locked, now, ct);
                await transaction.CommitAsync();

                result.ReturnedToNoPlan++;
            }

            result.Record(locked.PublicId, from, locked.Status);
        }

        await SendAsync(result, due, notice);
    }

    /// <summary>
    ///     Cancels the account's subscription at the configured provider, when it has one, and answers whether the
    ///     account may be written and which subscription the provider canceled, if it was asked to. Any outcome but
    ///     success, and billing off with a subscription still held, leaves it <c>PastDue</c> and is counted (ruling 4).
    /// </summary>
    private async Task<CancelResult> CancelSubscriptionAsync(
        RunCustomerBillingCommandOutput result, CustomerAccount account, CancellationToken ct)
    {
        var configured = billing.ConfiguredProviderName(billingProvider);

        if (!account.HasSubscriptionAt(configured))
        {
            if (account.BillingSubscriptionId is not null)
            {
                logger.LogWarning(
                    "Account {AccountId}'s subscription is held at {Provider}, no longer configured: it is not canceled here, and the operator cancels it there.",
                    account.PublicId, account.BillingProvider);
            }

            return new CancelResult(true, null);
        }

        if (configured is null)
        {
            result.CancelFailures++;
            logger.LogError(
                "Account {AccountId}'s grace has ended, but billing is off and its subscription can't be canceled: it stays past due.",
                account.PublicId);

            return new CancelResult(false, null);
        }

        var subscriptionId = account.BillingSubscriptionIdAt(configured)!;
        var cancel = await billingProvider.CancelSubscriptionAsync(subscriptionId, ct);

        if (cancel.Outcome == BillingOutcomes.Ok)
        {
            return new CancelResult(true, subscriptionId);
        }

        result.CancelFailures++;
        logger.LogError(
            "Account {AccountId}'s grace has ended, but {Provider} answered {Outcome} ({ErrorCode}) to the cancel of its subscription: it stays past due.",
            account.PublicId, configured, cancel.Outcome, cancel.ErrorCode);

        return new CancelResult(false, null);
    }

    // Step 3, the deletion of a suspended account's scopes (FR-BI-23), is stage 2c's Task 7.

    /// <summary>
    ///     Step 4 (ruling 6): each account in its grace period with a live holder gets the latest grace notice due,
    ///     once. An account whose latest notice is already recorded is not taken, so it never fills a batch.
    /// </summary>
    private async Task SendGraceNoticesAsync(RunCustomerBillingCommandOutput result, DateTime now, CancellationToken ct)
    {
        // DueGraceNotice, as SQL: kept beside it, and the same under the lock below.
        var twoDaysLeft = s_twoDays < billing.GracePeriod;
        var sevenDaysLeft = s_sevenDays < billing.GracePeriod;
        var twoDaysFrom = now + s_twoDays;
        var sevenDaysFrom = now + s_sevenDays;

        var due = await accounts.Query().AsNoTracking()
            .Where(x => x.Status == CustomerAccountStatuses.PastDue && x.GraceEndsAt > now
                                                                    && x.PersonId != null && !x.Person!.IsDeleted)
            .Select(x => new
            {
                x.Id,
                x.PublicId,
                GraceEndsAt = x.GraceEndsAt!.Value,
                Kind = twoDaysLeft && x.GraceEndsAt <= twoDaysFrom
                    ? CustomerNoticeKinds.GraceTwoDaysLeft
                    : sevenDaysLeft && x.GraceEndsAt <= sevenDaysFrom
                        ? CustomerNoticeKinds.GraceSevenDaysLeft
                        : CustomerNoticeKinds.GraceStarted
            })
            .Where(x => !recordedNotices.Query().Any(notice =>
                notice.CustomerAccountId == x.Id && notice.Kind == x.Kind && notice.CycleKey == x.GraceEndsAt))
            .OrderBy(x => x.GraceEndsAt).ThenBy(x => x.Id)
            .Take(BatchSize)
            .ToListAsync(ct);

        foreach (var account in due)
        {
            var dueAccount = new DueAccount(account.Id, account.PublicId);

            await ForAccountAsync(result, "grace notices", dueAccount,
                () => SendGraceNoticeAsync(result, dueAccount, now, ct));
        }
    }

    private async Task SendGraceNoticeAsync(
        RunCustomerBillingCommandOutput result, DueAccount due, DateTime now, CancellationToken ct)
    {
        PendingNotice? notice;

        await using (var transaction = await transactions.BeginAsync())
        {
            await locks.LockCustomerAccountAsync(due.Id);

            var account = await ReadAsync(due.Id, ct);

            // Restored, suspended or moved on since the batch was read: nothing of this stage is due.
            if (account is not { Status: CustomerAccountStatuses.PastDue, GraceEndsAt: { } endsAt } || endsAt <= now)
            {
                return;
            }

            notice = await RecordNoticeAsync(account, DueGraceNotice(endsAt, now), endsAt, endsAt, now);
            await transaction.CommitAsync();
        }

        await SendAsync(result, due, notice);
    }

    /// <summary>
    ///     The latest grace notice due at <paramref name="now" /> for a grace ending at <paramref name="graceEndsAt" />
    ///     (ruling 6). A reminder whose offset is at least the configured grace period is never due.
    /// </summary>
    private CustomerNoticeKinds DueGraceNotice(DateTime graceEndsAt, DateTime now)
    {
        if (s_twoDays < billing.GracePeriod && graceEndsAt <= now + s_twoDays)
        {
            return CustomerNoticeKinds.GraceTwoDaysLeft;
        }

        return s_sevenDays < billing.GracePeriod && graceEndsAt <= now + s_sevenDays
            ? CustomerNoticeKinds.GraceSevenDaysLeft
            : CustomerNoticeKinds.GraceStarted;
    }

    // Step 5, the suspension stage's notices and "your plan is full" (FR-BI-20), is stage 2c's Task 7.

    /// <summary>
    ///     Records the notice in the open transaction, and answers what to send once it commits: <c>null</c> when the
    ///     account has no live holder (ruling 10) or the notice was already recorded.
    /// </summary>
    private async Task<PendingNotice?> RecordNoticeAsync(
        CustomerAccount account, CustomerNoticeKinds kind, DateTime cycleKey, DateTime? date, DateTime now)
    {
        var holder = await accounts.Query()
            .Where(x => x.Id == account.Id && x.PersonId != null && !x.Person!.IsDeleted)
            .Select(x => new { x.Person!.Name, x.Person.Email })
            .FirstOrDefaultAsync();

        if (holder is null || !await notices.TryRecordAsync(account.Id, kind, cycleKey, now))
        {
            return null;
        }

        return new PendingNotice(holder.Email, new CustomerNoticeContent(kind, holder.Name, account.LapseCause, date));
    }

    /// <summary>Sends a notice recorded and committed; a failed send is counted and not retried.</summary>
    private async Task SendAsync(RunCustomerBillingCommandOutput result, DueAccount account, PendingNotice? notice)
    {
        if (notice is null)
        {
            return;
        }

        bool sent;

        try
        {
            sent = await noticeSender.SendAsync(notice.Email, notice.Content);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Sending the {Kind} notice of account {AccountId} threw.",
                notice.Content.Kind, account.PublicId);
            sent = false;
        }

        if (sent)
        {
            result.NoticesSent++;

            return;
        }

        result.NoticeFailures++;
        logger.LogWarning(
            "The {Kind} notice of account {AccountId} wasn't sent; it stays recorded and is not sent again.",
            notice.Content.Kind, account.PublicId);
    }

    /// <summary>Runs one step; a step that throws (its batch couldn't be read) is logged and fails the run.</summary>
    private async Task<bool> StepAsync(string step, Func<Task> run)
    {
        try
        {
            await run();

            return true;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "The customer billing step \"{Step}\" failed", step);

            return false;
        }
    }

    /// <summary>
    ///     Runs one account's part of a step; one that throws is logged, counted and skipped, so the run goes on to
    ///     the next account and the next run retries it. Its transaction, if open, is rolled back.
    /// </summary>
    private async Task ForAccountAsync(
        RunCustomerBillingCommandOutput result, string step, DueAccount account, Func<Task> run)
    {
        try
        {
            await run();
        }
        catch (Exception exception)
        {
            result.AccountsFailed++;
            logger.LogError(exception, "The customer billing step \"{Step}\" failed for account {AccountId}",
                step, account.PublicId);
        }
    }

    private static bool GraceEnded(CustomerAccount account, DateTime now) =>
        account is { Status: CustomerAccountStatuses.PastDue, GraceEndsAt: { } endsAt } && endsAt <= now;

    /// <summary>The account as stored now, untracked, so a copy read earlier in the run never answers for it.</summary>
    private Task<CustomerAccount?> ReadAsync(long accountId, CancellationToken ct) =>
        accounts.Query().AsNoTracking().FirstOrDefaultAsync(x => x.Id == accountId, ct);

    private async Task SaveAsync(CustomerAccount account, DateTime now, CancellationToken ct)
    {
        account.UpdatedAt = now;

        var update = await accounts.UpdateAsync(account, ct);

        if (!update.Success)
        {
            throw new InvalidOperationException(
                $"Saving the customer account failed: {string.Join("; ", update.Errors)}");
        }
    }

    private static DateTime Microseconds(DateTime value) =>
        new(value.Ticks - value.Ticks % 10, DateTimeKind.Utc);

    private sealed record DueAccount(long Id, Guid PublicId);

    private sealed record PendingNotice(string Email, CustomerNoticeContent Content);

    /// <param name="MayWrite">Whether the account may be suspended or returned to <c>NoPlan</c>.</param>
    /// <param name="Canceled">The subscription the provider canceled at the pass's request; <c>null</c> for none.</param>
    private sealed record CancelResult(bool MayWrite, string? Canceled);
}
