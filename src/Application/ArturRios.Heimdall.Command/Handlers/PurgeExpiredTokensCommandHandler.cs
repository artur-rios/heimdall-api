using ArturRios.Data.Relational.Core.Entities;
using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Retention;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="PurgeExpiredTokensCommand" /> (NFR-19): removes password reset tokens,
///     email verification tokens, two-factor email codes, unconfirmed pending registrations (UC-47),
///     spent application credentials (UC-55), ended registration-attempt notice budgets (FR-SR-14)
///     and the records of used Google ID tokens (FR-GO-21) whose retention period has run out, scope
///     owner invitations ended or expired more than 90 days ago (FR-SC-18), registration invitations
///     ended or expired more than 30 days ago (FR-RI-24), and waiting-list entries unconfirmed seven
///     days after their last email or confirmed 365 days ago (FR-WL-08), and billing events received more
///     than 365 days ago (FR-BI-17). All failures are returned as
///     errors on the <see cref="DataOutput{T}" /> rather than thrown.
/// </summary>
/// <remarks>
///     <para>
///         <b>What makes a row purgeable.</b> The four token and registration tables purge on
///         expiry: <c>ExpiresAt &lt;= now - grace</c>. It covers a used row and an expired-unused
///         row alike, and it is the only condition that can be applied to all four: neither
///         <see cref="PasswordResetToken" /> nor <see cref="EmailVerificationToken" /> records when
///         it was consumed, and only <see cref="TwoFactorEmailCode" /> carries a <c>CreatedAt</c>.
///         Expiry is a sound proxy in any case — each of these is issued with a lifetime measured
///         in minutes or hours, so a row's expiry is never far from its issue. A
///         <see cref="PendingRegistration" /> is held for the same grace period, so that following
///         a stale confirmation link answers "expired" rather than "invalid" for as long as it does
///         for the tokens.
///     </para>
///     <para>
///         An <see cref="ApplicationCredential" /> purges on a condition of its own: revoked or
///         expired at or before <c>now - grace</c>, whichever came first. Expiry alone would not
///         do — a credential may have none, and would then be kept for ever once revoked.
///     </para>
///     <para>
///         An <see cref="AttemptNoticeBudget" /> purges once its window ended at or before the
///         cutoff. An ended window counts nothing — the next notice starts a new one — so the row is
///         only a digest of an address waiting to be removed, and the grace keeps it no longer than a
///         token is kept.
///     </para>
///     <para>
///         A <see cref="GoogleIdTokenUse" /> purges on the token's own expiry, as the tokens above do:
///         an expired Google ID token is refused by its verifier whether or not its use is recorded,
///         so after the grace the record guards nothing.
///     </para>
///     <para>
///         A <see cref="ScopeOwnerInvitation" /> keeps a period of its own,
///         <see cref="DataRetentionOptions.ScopeInvitationRetention" />, counted from its end — or, for
///         one that ran out unanswered and was never ended, from its expiry. An ended invitation does
///         nothing; the period lets a scope's owners see who declined or let it lapse.
///     </para>
///     <para>
///         A <see cref="WaitingListEntry" /> is the personal data itself, not a token, so it keeps
///         the fixed periods of the Data Retention Schedule rather than the grace: unconfirmed, seven
///         days from its last email, whose link promises that long; confirmed, 365 days from its
///         confirmation.
///     </para>
///     <para>
///         <b>Why a live token is never at risk.</b> The cutoff is strictly in the past, so a token
///         that has not yet expired cannot match however the grace period is configured — the
///         options type refuses a zero or negative one. A person mid-recovery is never affected by
///         a run.
///     </para>
///     <para>
///         <b>Draining a backlog (#206).</b> Each table is taken a batch at a time, and the batch is
///         repeated while it comes back full, up to <see cref="DataRetentionOptions.MaxBatchesPerTick" />
///         batches a run. One batch a run held a table to 12,000 rows a day at the defaults, which a
///         backlog could outgrow for good; each batch is still its own short delete. A run that stops
///         at the cap counts what is left and reports it as <c>Backlog</c>, and so does one that passed
///         rows by (below).
///     </para>
///     <para>
///         <b>A batch never waits (#392).</b> Each batch is one statement and one transaction
///         (<see cref="IPurgeBatches" />): it locks the rows it selected <c>FOR UPDATE SKIP LOCKED</c>
///         and deletes the ones it got. A row another transaction holds — a hard delete removing it, an
///         anonymisation clearing it, a request spending or renewing it — is passed by and left to the
///         next run; its id is not selected again in this one, so the rows behind it are still reached.
///         Every table here goes this way, the ones no other write was ever seen to contend for included:
///         one rule for the whole purge is easier to keep than one a table.
///     </para>
///     <para>
///         That is what keeps the purge out of a deadlock. The requests that write the same rows take
///         them in orders of their own: a scope's or a person's hard delete and an anonymisation follow
///         the table for the invitations, and a foreign key does for a configuration's email codes and an
///         application's credentials. A batch that waited for one of those rows while holding another
///         could be one of two transactions waiting for each other, and PostgreSQL would end one
///         (<c>40P01</c>, NFR-33). A transaction that never waits cannot be, whatever order the other
///         takes its rows in. The purge's delete can wait for nothing else either: no foreign key refers
///         to a table it deletes from and no trigger fires there, so a delete touches only the batch's own
///         rows, and deleting a row asks nothing of the rows it refers to. What is left is a lock on the
///         table itself, which a change of schema takes and nothing in the API does; the statement asks
///         for its table before it holds any row, so it waits there holding nothing another write needs.
///     </para>
///     <para>
///         <b>What a row passed by costs.</b> It outlives its retention period by one more run — an hour
///         at the default <see cref="DataRetentionOptions.PurgeInterval" /> — each time it is held just
///         as a batch reaches it. A transaction holds a row for milliseconds, so a row is not passed by
///         twice running in practice, and nothing bounds it in principle. The run reports such rows in
///         <c>Backlog</c>, so a row that is never released shows as a backlog that does not drain.
///     </para>
///     <para>
///         <b>Running on more than one instance.</b> NFR-06 requires that no instance assume it is
///         alone, and two purges may overlap. Nothing is claimed between runs, and no instance is
///         elected: each run selects a batch and deletes what it can lock. Rows another instance's batch
///         holds, or has already deleted, are passed by like any other held row, so an instance removes
///         fewer than it selected, reports the true count, and goes on to the rows behind them instead of
///         waiting for the other to finish.
///     </para>
/// </remarks>
public class PurgeExpiredTokensCommandHandler(
    IAsyncReadOnlyRepository<PasswordResetToken, long> passwordResetTokenReader,
    IAsyncReadOnlyRepository<EmailVerificationToken, long> emailVerificationTokenReader,
    IAsyncReadOnlyRepository<TwoFactorEmailCode, long> twoFactorEmailCodeReader,
    IAsyncReadOnlyRepository<PendingRegistration, long> pendingRegistrationReader,
    IAsyncReadOnlyRepository<ApplicationCredential, long> applicationCredentialReader,
    IAsyncReadOnlyRepository<AttemptNoticeBudget, long> attemptNoticeBudgetReader,
    IAsyncReadOnlyRepository<GoogleIdTokenUse, string> googleIdTokenUseReader,
    IAsyncReadOnlyRepository<ScopeOwnerInvitation, long> scopeOwnerInvitationReader,
    IAsyncReadOnlyRepository<RegistrationInvitation, long> registrationInvitationReader,
    IAsyncReadOnlyRepository<WaitingListEntry, long> waitingListEntryReader,
    IAsyncReadOnlyRepository<BillingEvent, long> billingEventReader,
    IPurgeBatches batches,
    DataRetentionOptions retention)
    : ICommandHandlerAsync<PurgeExpiredTokensCommand, PurgeExpiredTokensCommandOutput>
{
    public async Task<DataOutput<PurgeExpiredTokensCommandOutput?>> HandleAsync(PurgeExpiredTokensCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<PurgeExpiredTokensCommandOutput?>.New;
        var cutoff = DateTime.UtcNow - retention.SingleUseTokenGrace;

        // Oldest first, so a backlog drains in the order it accumulated and no row can be starved by
        // fresher ones arriving ahead of it.
        var passwordResetTokens = await PurgeAsync<PasswordResetToken, long>(
            passwordResetTokenReader.Query()
                .Where(token => token.ExpiresAt <= cutoff)
                .OrderBy(token => token.ExpiresAt));

        var emailVerificationTokens = await PurgeAsync<EmailVerificationToken, long>(
            emailVerificationTokenReader.Query()
                .Where(token => token.ExpiresAt <= cutoff)
                .OrderBy(token => token.ExpiresAt));

        var twoFactorEmailCodes = await PurgeAsync<TwoFactorEmailCode, long>(
            twoFactorEmailCodeReader.Query()
                .Where(code => code.ExpiresAt <= cutoff)
                .OrderBy(code => code.ExpiresAt));

        var pendingRegistrations = await PurgeAsync<PendingRegistration, long>(
            pendingRegistrationReader.Query()
                .Where(registration => registration.ExpiresAt <= cutoff)
                .OrderBy(registration => registration.ExpiresAt));

        // UC-55: a revoked or expired credential can never be accepted again, so after the same
        // grace as the single-use tokens it is removed — revoked or expired, whichever came first.
        var applicationCredentials = await PurgeAsync<ApplicationCredential, long>(
            applicationCredentialReader.Query()
                .Where(credential => (credential.RevokedAt != null && credential.RevokedAt <= cutoff) ||
                                     (credential.ExpiresAt != null && credential.ExpiresAt <= cutoff))
                .OrderBy(credential => credential.RevokedAt ?? credential.ExpiresAt));

        // FR-SR-14: a notice budget whose window has ended counts nothing any more.
        var attemptNoticeBudgets = await PurgeAsync<AttemptNoticeBudget, long>(
            attemptNoticeBudgetReader.Query()
                .Where(budget => budget.WindowEndsAt <= cutoff)
                .OrderBy(budget => budget.WindowEndsAt));

        // FR-GO-21: an expired Google ID token cannot be accepted again, used or not.
        var googleIdTokenUses = await PurgeAsync<GoogleIdTokenUse, string>(
            googleIdTokenUseReader.Query()
                .Where(use => use.ExpiresAt <= cutoff)
                .OrderBy(use => use.ExpiresAt));

        // FR-SC-18: an invitation that ended, or ran out unanswered, is kept 90 days and then removed.
        var invitationCutoff = DateTime.UtcNow - retention.ScopeInvitationRetention;

        var scopeOwnerInvitations = await PurgeAsync<ScopeOwnerInvitation, long>(
            scopeOwnerInvitationReader.Query()
                .Where(invitation => (invitation.EndedAt != null && invitation.EndedAt <= invitationCutoff) ||
                                     (invitation.EndedAt == null && invitation.ExpiresAt <= invitationCutoff))
                .OrderBy(invitation => invitation.EndedAt ?? invitation.ExpiresAt));

        // FR-RI-24: an invitation ended when it was used, else at the earlier of its revocation and its expiry
        // (an expired or exhausted one at its expiry), and is kept 30 days from then. The earlier, because a new
        // send revokes the address's unused, unrevoked invitation even when it has long expired, and that late
        // RevokedAt must not restart the clock. The conditional is SQL's CASE, so the comparison runs in the
        // database; a null RevokedAt compares false there as in C#. One still pending and unexpired has not
        // ended: its expiry is in the future, so no cutoff reaches it.
        var registrationCutoff = DateTime.UtcNow - retention.RegistrationInvitationRetention;

        var registrationInvitations = await PurgeAsync<RegistrationInvitation, long>(
            registrationInvitationReader.Query()
                .Where(invitation => (invitation.UsedAt ??
                                      (invitation.RevokedAt < invitation.ExpiresAt
                                          ? invitation.RevokedAt
                                          : invitation.ExpiresAt)) <= registrationCutoff)
                .OrderBy(invitation => invitation.UsedAt ??
                                       (invitation.RevokedAt < invitation.ExpiresAt
                                           ? invitation.RevokedAt
                                           : invitation.ExpiresAt)));

        // FR-WL-08: an entry nobody confirmed is kept seven days from its last email, so a resent link works for
        // the seven days that email promises, and a confirmed one 365 days from its confirmation. Fixed periods,
        // not the token grace: the entry is the personal data, not a token.
        var unconfirmedCutoff = DateTime.UtcNow - retention.UnconfirmedWaitingListRetention;
        var confirmedCutoff = DateTime.UtcNow - retention.ConfirmedWaitingListRetention;

        var waitingListEntries = await PurgeAsync<WaitingListEntry, long>(
            waitingListEntryReader.Query()
                .Where(entry => (entry.ConfirmedAt == null && entry.LastEmailSentAt <= unconfirmedCutoff) ||
                                (entry.ConfirmedAt != null && entry.ConfirmedAt <= confirmedCutoff))
                .OrderBy(entry => entry.ConfirmedAt ?? entry.LastEmailSentAt));

        // FR-BI-17: a billing event is kept 365 days from when it was received, whatever it did.
        var billingEventCutoff = DateTime.UtcNow - retention.BillingEventRetention;

        var billingEvents = await PurgeAsync<BillingEvent, long>(
            billingEventReader.Query()
                .Where(billingEvent => billingEvent.ReceivedAt <= billingEventCutoff)
                .OrderBy(billingEvent => billingEvent.ReceivedAt));

        // Every table is attempted before the run reports, so one failing table does not hide
        // whether the others were cleared — and the next run retries whatever was missed.
        var errors = passwordResetTokens.Errors
            .Concat(emailVerificationTokens.Errors)
            .Concat(twoFactorEmailCodes.Errors)
            .Concat(pendingRegistrations.Errors)
            .Concat(applicationCredentials.Errors)
            .Concat(attemptNoticeBudgets.Errors)
            .Concat(googleIdTokenUses.Errors)
            .Concat(scopeOwnerInvitations.Errors)
            .Concat(registrationInvitations.Errors)
            .Concat(waitingListEntries.Errors)
            .Concat(billingEvents.Errors)
            .ToList();

        var purged = new PurgeExpiredTokensCommandOutput
        {
            PasswordResetTokensPurged = passwordResetTokens.Count,
            EmailVerificationTokensPurged = emailVerificationTokens.Count,
            TwoFactorEmailCodesPurged = twoFactorEmailCodes.Count,
            PendingRegistrationsPurged = pendingRegistrations.Count,
            ApplicationCredentialsPurged = applicationCredentials.Count,
            AttemptNoticeBudgetsPurged = attemptNoticeBudgets.Count,
            GoogleIdTokenUsesPurged = googleIdTokenUses.Count,
            ScopeOwnerInvitationsPurged = scopeOwnerInvitations.Count,
            RegistrationInvitationsPurged = registrationInvitations.Count,
            WaitingListEntriesPurged = waitingListEntries.Count,
            BillingEventsPurged = billingEvents.Count,
            Backlog = passwordResetTokens.Backlog + emailVerificationTokens.Backlog +
                      twoFactorEmailCodes.Backlog + pendingRegistrations.Backlog +
                      applicationCredentials.Backlog + attemptNoticeBudgets.Backlog +
                      googleIdTokenUses.Backlog + scopeOwnerInvitations.Backlog + registrationInvitations.Backlog +
                      waitingListEntries.Backlog + billingEvents.Backlog
        };

        // The counts ride along with the errors: batches removed before a failure are gone, and the run's
        // record should say so rather than claim nothing happened.
        if (errors.Count > 0)
        {
            return output.WithData(purged).WithErrors(errors);
        }

        // A run that removed nothing is a success: most runs find nothing to do, and a failed
        // outcome would fill the audit trail with refusals that never happened.
        return output
            .WithData(purged)
            .WithMessage(RetentionMessages.ExpiredTokensPurged);
    }

    /// <summary>
    ///     Removes the candidates <c>PurgeBatchSize</c> at a time, repeating while a batch comes back
    ///     full, for at most <c>MaxBatchesPerTick</c> batches. Reports how many rows were actually
    ///     removed, how many are still due when the run stopped at the cap or passed rows by, and the
    ///     persistence error if a delete failed — which ends the table's run, keeping what earlier batches
    ///     removed.
    /// </summary>
    /// <remarks>
    ///     A batch deletes the rows no other transaction holds and passes the others by
    ///     (<see cref="IPurgeBatches" />). The ids of a batch that left any are not selected again in this run,
    ///     so the rows behind them are reached: a batch of only-held rows neither ends the table's run nor is
    ///     offered twice. The run ends when a batch comes back short — every row due was offered once — or at
    ///     the cap, whichever is first.
    /// </remarks>
    private async Task<(int Count, int Backlog, IEnumerable<string> Errors)> PurgeAsync<T, TKey>(
        IQueryable<T> candidates)
        where T : Entity<TKey>
        where TKey : IEquatable<TKey>
    {
        var removed = 0;
        var everyRowOffered = false;

        // The ids of the batches that left a row: held by another write, or already gone.
        var passedBy = new List<TKey>();

        for (var batch = 0; batch < retention.MaxBatchesPerTick && !everyRowOffered; batch++)
        {
            var due = passedBy.Count == 0 ? candidates : candidates.Where(entity => !passedBy.Contains(entity.Id));

            var ids = await due
                .Take(retention.PurgeBatchSize)
                .Select(entity => entity.Id)
                .ToListAsync();

            // A batch that is not full took the last of what is due.
            everyRowOffered = ids.Count < retention.PurgeBatchSize;

            if (ids.Count == 0)
            {
                break;
            }

            int count;

            try
            {
                count = await batches.DeleteUnheldAsync<T, TKey>(ids);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // As a repository reports it: the class of the failure, and nothing of the database's own text.
                return (removed, 0, [RelationalErrors.Describe(exception)]);
            }

            // The count is what the delete removed, not what was selected: they differ when a row was held or
            // another instance got there first, and the trail should record what this run did rather than
            // what it intended.
            removed += count;

            if (count < ids.Count)
            {
                passedBy.AddRange(ids);
            }
        }

        // Counted only when something may be left: the run stopped at the cap, or it passed rows by. A row
        // passed by because another write was deleting it is gone by now or soon will be; one that was only
        // locked is still due, and the next run takes it.
        var backlog = everyRowOffered && passedBy.Count == 0 ? 0 : await candidates.CountAsync();

        return (removed, backlog, []);
    }
}
