using ArturRios.Billing;
using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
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
///         <item>grace ended: the account is suspended, or returned to <c>NoPlan</c> when it is billed for no scope
///             (FR-BI-21);</item>
///         <item>the deletion of a suspended account's scopes (FR-BI-23);</item>
///         <item>the grace stage's notices (FR-BI-20);</item>
///         <item>the suspension stage's notices and "your plan is full" (FR-BI-20).</item>
///     </list>
///     With billing off it does none of them (ruling J): the customer can't pay, so it holds every account until a
///     provider is configured. It never calls the provider: the provider retries a failed payment and decides its
///     outcome, and its events move the account (UC-79); an account it suspended has no deletion date, so no step
///     takes it until its subscription is canceled.
/// </summary>
/// <remarks>
///     <para>
///         <b>Every transition is its own transaction.</b> Lock the account's row, read it again, check the step's
///         condition again, change it, save, commit. An account restored meanwhile — an <i>active</i> event from the
///         provider, a grant — is read as restored and left alone, and the provider's webhook, which takes the same
///         row lock, waits only for the write, never for the pass.
///     </para>
///     <para>
///         <b>The deletion takes the scopes' locks first.</b> In one transaction: every scope billed to the account,
///         live or logically deleted, is locked and purged (<see cref="ICustomerScopeCascade.PurgeBilledScopesAsync" />),
///         then the account's row is locked, read again and checked again: scope rows first, then the account, the
///         order UC-05 and every deletion take them, so the two never deadlock. An account restored meanwhile rolls the purge back, so nothing is deleted. A second
///         instance waits on the scopes' locks, then finds them gone and the account no longer suspended.
///     </para>
///     <para>
///         <b>Failures.</b> An account whose step throws is logged at Error, counted, and skipped. It fails the
///         run, with the output still set, while the other accounts' work stays committed (ruling 9) and audited. A
///         write a repository returns as failed is thrown like any other failure of a step, as a
///         <see cref="WriteFailedException" /> that carries the repository's errors (#425). A
///         notice is recorded before it is sent and only sent when this run recorded it; a failed send is counted, not
///         retried, and doesn't fail the run.
///     </para>
/// </remarks>
public class RunCustomerBillingCommandHandler(
    IAsyncRepository<CustomerAccount, long> accounts,
    IAsyncReadOnlyRepository<Scope, long> scopes,
    IAsyncReadOnlyRepository<CustomerNotice, long> recordedNotices,
    IAsyncReadOnlyRepository<Person, long> persons,
    IAsyncReadOnlyRepository<GoogleUser, long> googleUsers,
    IWriteTransactions transactions,
    IInvariantLocks locks,
    ICustomerNotices notices,
    ICustomerNoticeSender noticeSender,
    ICustomerScopeCascade customerCascade,
    ICustomerLimits limits,
    BillingOptions billing,
    TimeProvider clock,
    ILogger<RunCustomerBillingCommandHandler> logger)
    : ICommandHandlerAsync<RunCustomerBillingCommand, RunCustomerBillingCommandOutput>
{
    /// <summary>The most accounts one step of one run takes (ruling 9).</summary>
    public const int BatchSize = 100;

    private static readonly TimeSpan s_sevenDays = TimeSpan.FromDays(7);
    private static readonly TimeSpan s_twoDays = TimeSpan.FromDays(2);
    private static readonly TimeSpan s_thirtyDays = TimeSpan.FromDays(30);

    public async Task<DataOutput<RunCustomerBillingCommandOutput?>> HandleAsync(
        RunCustomerBillingCommand command, CancellationToken cancellationToken = default)
    {
        // To the microsecond PostgreSQL keeps, so a date written now and read back as a notice's cycle key is the
        // same value.
        var now = Microseconds(clock.GetUtcNow().UtcDateTime);
        var result = new RunCustomerBillingCommandOutput();

        // Ruling J: with billing off the customer can't pay (UC-76 answers 503), so a grace email would ask the
        // impossible and a deletion couldn't be prevented. The pass holds every account until a provider is
        // configured: no grant ends, no grace starts or ends, nothing is deleted, no notice is recorded or sent.
        if (!billing.Enabled)
        {
            return DataOutput<RunCustomerBillingCommandOutput?>.New
                .WithData(result)
                .WithMessage(CustomerBillingMessages.PassRan);
        }

        var stepFailed = false;

        stepFailed |= !await StepAsync("grants ended", () => EndGrantsAsync(result, now, cancellationToken));
        stepFailed |= !await StepAsync("grace ended", () => EndGracesAsync(result, now, cancellationToken));
        stepFailed |= !await StepAsync("deletion", () => DeleteScopesAsync(result, now, cancellationToken));
        stepFailed |= !await StepAsync("grace notices", () => SendGraceNoticesAsync(result, now, cancellationToken));
        stepFailed |= !await StepAsync("suspension notices",
            () => SendSuspensionNoticesAsync(result, now, cancellationToken));
        stepFailed |= !await StepAsync("plan full", () => SendPlanFullNoticesAsync(result, now, cancellationToken));

        var output = DataOutput<RunCustomerBillingCommandOutput?>.New
            .WithData(result)
            .WithMessage(CustomerBillingMessages.PassRan);

        List<string> errors = [];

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
    ///     Step 2 (FR-BI-21): a grace period that has ended. The account is suspended, or returned to <c>NoPlan</c> when
    ///     it is billed for no scope. Nothing is asked of the provider: a subscription the account still holds is one a
    ///     free grant was made over, or one at a provider no longer configured, and the operator cancels it there.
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

    private async Task EndGraceAsync(RunCustomerBillingCommandOutput result, DueAccount due, DateTime now, CancellationToken ct)
    {
        PendingNotice? notice = null;

        await using (var transaction = await transactions.BeginAsync())
        {
            await locks.LockCustomerAccountAsync(due.Id);

            var locked = await ReadAsync(due.Id, ct);

            // Restored since the batch was read (an active event, or a grant): left as it is.
            if (locked is null || !GraceEnded(locked, now))
            {
                return;
            }

            if (locked.BillingSubscriptionId is not null)
            {
                // Suspending forgets the subscription, so this line is the only record of what the operator must
                // cancel, and where.
                logger.LogWarning(
                    "Account {AccountId}'s subscription {SubscriptionId} at {Provider} is still held as its grace ends: it is not canceled here, and the operator cancels it there.",
                    locked.PublicId, locked.BillingSubscriptionId, locked.BillingProvider);
            }

            var from = locked.Status;

            if (await scopes.Query().AnyAsync(x => x.CustomerAccountId == locked.Id, ct))
            {
                locked.Suspend(now, billing.DeletionPeriod);
                await SaveAsync(locked, now, ct);
                notice = await RecordNoticeAsync(
                    locked, CustomerNoticeKinds.Suspended, locked.SuspendedAt!.Value, locked.DeletionDueAt, now, ct);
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
    ///     Step 3 (FR-BI-23, ruling 7): a suspended account whose deletion date has come has every scope billed to it
    ///     hard-deleted, and returns to <c>NoPlan</c>.
    /// </summary>
    private async Task DeleteScopesAsync(RunCustomerBillingCommandOutput result, DateTime now, CancellationToken ct)
    {
        var settled = now - s_checkoutSettling;
        var due = await accounts.Query().AsNoTracking()
            .Where(x => x.Status == CustomerAccountStatuses.Suspended && x.SuspendedAt != null && x.DeletionDueAt <= now)
            .Where(x => x.PendingCheckoutAt == null || x.PendingCheckoutAt <= settled)
            .OrderBy(x => x.DeletionDueAt).ThenBy(x => x.Id)
            .Select(x => new DueAccount(x.Id, x.PublicId))
            .Take(BatchSize)
            .ToListAsync(ct);

        foreach (var account in due)
        {
            await ForAccountAsync(result, "deletion", account, () => DeleteAccountScopesAsync(result, account, now, ct));
        }
    }

    private async Task DeleteAccountScopesAsync(
        RunCustomerBillingCommandOutput result, DueAccount due, DateTime now, CancellationToken ct)
    {
        // Restored since the batch was read (a payment or a grant): not worth a purge only to roll it back.
        if (await ReadAsync(due.Id, ct) is not { } current || !DeletionDue(current, now))
        {
            return;
        }

        PendingNotice? notice;

        // Leaving this block by any return or exception before the commit rolls the purge back: nothing is deleted.
        await using (var transaction = await transactions.BeginAsync())
        {
            // The scope rows first, then the account's row: the order UC-05 and every deletion take them.
            var purge = await customerCascade.PurgeBilledScopesAsync(due.Id);

            if (purge.Errors.Count > 0)
            {
                throw new WriteFailedException(
                    $"Deleting the account's scopes failed: {string.Join("; ", purge.Errors)}", purge.Errors);
            }

            await locks.LockCustomerAccountAsync(due.Id);

            var locked = await ReadAsync(due.Id, ct);

            if (locked is null || locked is { Status: CustomerAccountStatuses.NoPlan, SuspendedAt: null })
            {
                // Handled elsewhere: another run deleted its scopes first (or the account with them), or the holder's
                // deletion or erasure took the account off its plan (CustomerScopeCascade.WithoutPlanAsync). Nothing
                // is left to do.
                logger.LogInformation(
                    "Account {AccountId}'s deletion was already handled elsewhere (another run of the billing pass, or its holder's deletion): skipped.",
                    due.PublicId);

                return;
            }

            if (!DeletionDue(locked, now))
            {
                logger.LogWarning(
                    "Account {AccountId} was restored while its scopes were being deleted: nothing is deleted, and it is left {Status}.",
                    due.PublicId, locked.Status);

                return;
            }

            // Under the account's lock no scope can be billed to it any more: a customer's creation (UC-01, #393)
            // and a move (UC-82) take this lock before they bill one. One billed between the purge's last read and
            // this lock would outlive the deletion, so the account is retried by the next run instead.
            if (await scopes.Query().AnyAsync(x => x.CustomerAccountId == locked.Id, ct))
            {
                throw new InvalidOperationException(
                    "A scope was billed to the account while its scopes were being deleted.");
            }

            var from = locked.Status;

            // Keyed and dated by the suspension being ended (ruling 7). An account whose scopes were all hard-deleted
            // during the countdown had nothing deleted now, so nothing is announced: it simply leaves its plan.
            var suspendedAt = locked.SuspendedAt!.Value;
            notice = purge.Scopes > 0
                ? await RecordNoticeAsync(locked, CustomerNoticeKinds.ScopesDeleted, suspendedAt, suspendedAt, now, ct)
                : null;

            // The provider's customer is kept, so the portal still shows the invoices.
            locked.ReturnToNoPlan();
            await SaveAsync(locked, now, ct);

            // A holderless account with no scope left goes, as after UC-05 (UC-82). Its suspended->noPlan entry below
            // is kept all the same, though the account itself was deleted: it is the deletion's trace, and it names
            // only the account's public id.
            // A delete that fails is thrown, as every failure of a step is: nothing of the account is deleted.
            (await customerCascade.DeleteIfOrphanedAsync(locked.Id)).ThrowIfFailed();
            await transaction.CommitAsync();

            // Public ids only: a scope's name, or anyone's email, stays out of the log.
            logger.LogInformation(
                "Account {AccountId}'s deletion date had come: its {Count} billed scopes were deleted: {ScopeIds}.",
                due.PublicId, purge.Scopes, string.Join(", ", purge.ScopeIds));

            result.ScopesDeleted += purge.Scopes;
            result.DeletionsCompleted++;
            result.Record(locked.PublicId, from, locked.Status);
        }

        await SendAsync(result, due, notice);
    }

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
            .Where(x => x.Status == CustomerAccountStatuses.PastDue && x.GraceEndsAt > now)
            .Where(CustomerAccount.LiveHolder)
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

            notice = await RecordNoticeAsync(account, DueGraceNotice(endsAt, now), endsAt, endsAt, now, ct);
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

    /// <summary>
    ///     Step 5, the suspension stage (ruling 6): each suspended account with a live holder, its deletion still to
    ///     come, gets the latest suspension notice due, once per suspension. The <c>Suspended</c> notice step 2 sent
    ///     has the same key, so it is never sent twice.
    /// </summary>
    private async Task SendSuspensionNoticesAsync(
        RunCustomerBillingCommandOutput result, DateTime now, CancellationToken ct)
    {
        // DueSuspensionNotice, as SQL: kept beside it, and the same under the lock below.
        var sevenDaysLeft = s_sevenDays < billing.DeletionPeriod;
        var thirtyDaysLeft = s_thirtyDays < billing.DeletionPeriod;
        var sevenDaysFrom = now + s_sevenDays;
        var thirtyDaysFrom = now + s_thirtyDays;

        var due = await accounts.Query().AsNoTracking()
            .Where(x => x.Status == CustomerAccountStatuses.Suspended && x.SuspendedAt != null && x.DeletionDueAt > now)
            .Where(CustomerAccount.LiveHolder)
            // "Your data will be deleted" is untrue of an account whose scopes were all hard-deleted meanwhile.
            .Where(x => scopes.Query().Any(scope => scope.CustomerAccountId == x.Id))
            .Select(x => new
            {
                x.Id,
                x.PublicId,
                SuspendedAt = x.SuspendedAt!.Value,
                DeletionDueAt = x.DeletionDueAt!.Value,
                Kind = sevenDaysLeft && x.DeletionDueAt <= sevenDaysFrom
                    ? CustomerNoticeKinds.DeletionSevenDaysLeft
                    : thirtyDaysLeft && x.DeletionDueAt <= thirtyDaysFrom
                        ? CustomerNoticeKinds.DeletionThirtyDaysLeft
                        : CustomerNoticeKinds.Suspended
            })
            .Where(x => !recordedNotices.Query().Any(notice =>
                notice.CustomerAccountId == x.Id && notice.Kind == x.Kind && notice.CycleKey == x.SuspendedAt))
            .OrderBy(x => x.DeletionDueAt).ThenBy(x => x.Id)
            .Take(BatchSize)
            .ToListAsync(ct);

        foreach (var account in due)
        {
            var dueAccount = new DueAccount(account.Id, account.PublicId);

            await ForAccountAsync(result, "suspension notices", dueAccount,
                () => SendSuspensionNoticeAsync(result, dueAccount, now, ct));
        }
    }

    private async Task SendSuspensionNoticeAsync(
        RunCustomerBillingCommandOutput result, DueAccount due, DateTime now, CancellationToken ct)
    {
        PendingNotice? notice;

        await using (var transaction = await transactions.BeginAsync())
        {
            await locks.LockCustomerAccountAsync(due.Id);

            var account = await ReadAsync(due.Id, ct);

            // Restored, deleted or moved on since the batch was read: nothing of this stage is due.
            if (account is not
                {
                    Status: CustomerAccountStatuses.Suspended, SuspendedAt: { } suspendedAt,
                    DeletionDueAt: { } deletionDueAt
                } || deletionDueAt <= now)
            {
                return;
            }

            notice = await RecordNoticeAsync(
                account, DueSuspensionNotice(deletionDueAt, now), suspendedAt, deletionDueAt, now, ct);
            await transaction.CommitAsync();
        }

        await SendAsync(result, due, notice);
    }

    /// <summary>
    ///     The latest suspension notice due at <paramref name="now" /> for a deletion due at
    ///     <paramref name="deletionDueAt" /> (ruling 6). A reminder whose offset is at least the configured deletion
    ///     period is never due.
    /// </summary>
    private CustomerNoticeKinds DueSuspensionNotice(DateTime deletionDueAt, DateTime now)
    {
        if (s_sevenDays < billing.DeletionPeriod && deletionDueAt <= now + s_sevenDays)
        {
            return CustomerNoticeKinds.DeletionSevenDaysLeft;
        }

        return s_thirtyDays < billing.DeletionPeriod && deletionDueAt <= now + s_thirtyDays
            ? CustomerNoticeKinds.DeletionThirtyDaysLeft
            : CustomerNoticeKinds.Suspended;
    }

    /// <summary>
    ///     Step 5, "your plan is full" (ruling 8): an account in force with a live holder whose users are at or past
    ///     its plan's <c>MaxUsers</c> is told once per billing period, or, on a free grant with no period, once per
    ///     UTC month. An account already told for its period is not taken, so it never fills a batch.
    /// </summary>
    private async Task SendPlanFullNoticesAsync(
        RunCustomerBillingCommandOutput result, DateTime now, CancellationToken ct)
    {
        var monthStart = MonthStart(now);

        // CustomerLimits' count of the users in an account's live billed scopes, as SQL, so only full accounts are
        // taken; the count is read again through CustomerLimits under the lock below.
        var users = persons.Query().Where(Person.Active);
        var liveGoogleUsers = googleUsers.Query();

        var due = await accounts.Query().AsNoTracking()
            .Where(x => x.Status == CustomerAccountStatuses.Active && x.PlanId != null
                        && (!x.IsComplimentary || x.ComplimentaryUntil == null || x.ComplimentaryUntil > now))
            .Where(CustomerAccount.LiveHolder)
            .Select(x => new
            {
                x.Id,
                x.PublicId,
                // PlanFullCycleKey, as SQL.
                CycleKey = x.IsComplimentary || x.CurrentPeriodEndsAt == null
                    ? monthStart
                    : x.CurrentPeriodEndsAt!.Value,
                x.Plan!.MaxUsers,
                Users = users.Count(person => person.RoleId == (long)Roles.User && person.ScopeMembership != null
                                              && person.ScopeMembership.Scope.CustomerAccountId == x.Id
                                              && !person.ScopeMembership.Scope.IsDeleted)
                        + liveGoogleUsers.Count(googleUser => !googleUser.IsDeleted
                                                              && googleUser.Scope.CustomerAccountId == x.Id
                                                              && !googleUser.Scope.IsDeleted)
            })
            .Where(x => x.Users >= x.MaxUsers)
            .Where(x => !recordedNotices.Query().Any(notice =>
                notice.CustomerAccountId == x.Id && notice.Kind == CustomerNoticeKinds.PlanFull
                                                 && notice.CycleKey == x.CycleKey))
            .OrderBy(x => x.CycleKey).ThenBy(x => x.Id)
            .Take(BatchSize)
            .ToListAsync(ct);

        foreach (var account in due)
        {
            var dueAccount = new DueAccount(account.Id, account.PublicId);

            await ForAccountAsync(result, "plan full", dueAccount,
                () => SendPlanFullNoticeAsync(result, dueAccount, now, ct));
        }
    }

    private async Task SendPlanFullNoticeAsync(
        RunCustomerBillingCommandOutput result, DueAccount due, DateTime now, CancellationToken ct)
    {
        PendingNotice? notice;

        await using (var transaction = await transactions.BeginAsync())
        {
            await locks.LockCustomerAccountAsync(due.Id);

            var account = await accounts.Query().AsNoTracking()
                .Include(x => x.Plan)
                .FirstOrDefaultAsync(x => x.Id == due.Id, ct);

            // No longer in force, or no longer full, since the batch was read.
            if (account is null || !account.IsActiveAt(now) || account.Plan is null)
            {
                return;
            }

            var usage = await limits.UsageAsync(account.Id, ct);

            if (usage.Users < account.Plan.MaxUsers)
            {
                return;
            }

            notice = await RecordNoticeAsync(
                account, CustomerNoticeKinds.PlanFull, PlanFullCycleKey(account, now), null, now, ct,
                usage.Users, account.Plan.MaxUsers);
            await transaction.CommitAsync();
        }

        await SendAsync(result, due, notice);
    }

    /// <summary>
    ///     The billing period a <c>PlanFull</c> notice belongs to (ruling 8, ruling H): the current UTC month on a free
    ///     grant, or without a period end; otherwise the paid period's end. A grant keeps the period end of a
    ///     subscription the account once had, which must not key every month's notice to one past date.
    /// </summary>
    private static DateTime PlanFullCycleKey(CustomerAccount account, DateTime now) =>
        account.IsComplimentary || account.CurrentPeriodEndsAt is null
            ? MonthStart(now)
            : account.CurrentPeriodEndsAt.Value;

    /// <summary>The first instant of <paramref name="now" />'s UTC month: a free grant's "billing period".</summary>
    private static DateTime MonthStart(DateTime now) => new(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    ///     Records the notice in the open transaction, and answers what to send once it commits: <c>null</c> when the
    ///     account has no live holder (ruling 10, <see cref="CustomerAccount.LiveHolder" />) or the notice was already
    ///     recorded. The notice counts its days left from <paramref name="now" />, when it is sent.
    /// </summary>
    private async Task<PendingNotice?> RecordNoticeAsync(
        CustomerAccount account, CustomerNoticeKinds kind, DateTime cycleKey, DateTime? date, DateTime now,
        CancellationToken ct, int? users = null, int? maxUsers = null)
    {
        var holder = await accounts.Query()
            .Where(x => x.Id == account.Id)
            .Where(CustomerAccount.LiveHolder)
            .Select(x => new { x.Person!.Name, x.Person.Email })
            .FirstOrDefaultAsync(ct);

        if (holder is null || !await notices.TryRecordAsync(account.Id, kind, cycleKey, now))
        {
            return null;
        }

        return new PendingNotice(holder.Email,
            new CustomerNoticeContent(kind, holder.Name, account.LapseCause, date, users, maxUsers, now));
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

    private static bool DeletionDue(CustomerAccount account, DateTime now) =>
        account is { Status: CustomerAccountStatuses.Suspended, SuspendedAt: not null, DeletionDueAt: { } dueAt }
        && dueAt <= now
        && (account.PendingCheckoutAt is not { } checkoutAt || checkoutAt <= now - s_checkoutSettling);

    /// <summary>
    ///     How long a checkout holds a due deletion back: the provider retries an event's delivery for up to three days, so a
    ///     checkout paid just before the deletion date may restore the account that long after (FR-BI-23).
    /// </summary>
    private static readonly TimeSpan s_checkoutSettling = TimeSpan.FromDays(3);

    /// <summary>The account as stored now, untracked, so a copy read earlier in the run never answers for it.</summary>
    private Task<CustomerAccount?> ReadAsync(long accountId, CancellationToken ct) =>
        accounts.Query().AsNoTracking().FirstOrDefaultAsync(x => x.Id == accountId, ct);

    private async Task SaveAsync(CustomerAccount account, DateTime now, CancellationToken ct)
    {
        account.UpdatedAt = now;

        var update = await accounts.UpdateAsync(account, ct);

        if (!update.Success)
        {
            throw new WriteFailedException(
                $"Saving the customer account failed: {string.Join("; ", update.Errors)}", update.Errors);
        }
    }

    private static DateTime Microseconds(DateTime value) =>
        new(value.Ticks - value.Ticks % 10, DateTimeKind.Utc);

    private sealed record DueAccount(long Id, Guid PublicId);

    private sealed record PendingNotice(string Email, CustomerNoticeContent Content);
}
