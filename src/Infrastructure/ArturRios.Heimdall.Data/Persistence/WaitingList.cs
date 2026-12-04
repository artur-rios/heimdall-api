using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ArturRios.Heimdall.Data.Persistence;

public sealed class WaitingList(AppDbContext context) : IWaitingList
{
    public async Task<bool> TryAddAsync(WaitingListEntry entry)
    {
        // A repeat join is the ordinary path: look first, so it never becomes a refused INSERT, which EF logs as an
        // Error and PostgreSQL logs with the address in its DETAIL (NFR-22). The catch below is for the race only.
        var address = entry.Email.ToLowerInvariant();

        if (await context.WaitingListEntries.AnyAsync(x => x.Email.ToLower() == address))
        {
            return false;
        }

        context.WaitingListEntries.Add(entry);

        try
        {
            await context.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            // Listed already, possibly by a join that won the race a moment ago (FR-WL-01).
            context.Entry(entry).State = EntityState.Detached;
            return false;
        }
    }

    public Task<bool> TryRenewUnconfirmedAsync(string email, string newTokenHash, DateTime now, TimeSpan resendAfter) =>
        TryRenewAsync(email, confirmed: false, newTokenHash, now, resendAfter);

    public Task<bool> TryRenewConfirmedAsync(string email, string newTokenHash, DateTime now, TimeSpan resendAfter) =>
        TryRenewAsync(email, confirmed: true, newTokenHash, now, resendAfter);

    // One conditional statement (NFR-27): of two overlapping renewals, the second re-reads the row the first wrote
    // once its lock is released, and finds it mailed too recently.
    private async Task<bool> TryRenewAsync(string email, bool confirmed, string newTokenHash, DateTime now,
        TimeSpan resendAfter)
    {
        var address = email.ToLowerInvariant();
        var mailedBy = now - resendAfter;

        return await context.WaitingListEntries
            .Where(x => x.Email.ToLower() == address && (x.ConfirmedAt != null) == confirmed &&
                        x.LastEmailSentAt <= mailedBy)
            .ExecuteUpdateAsync(set => set
                .SetProperty(x => x.ConfirmationTokenHash, newTokenHash)
                .SetProperty(x => x.LastEmailSentAt, now)) == 1;
    }

    public async Task<WaitingListEntry?> ConfirmAsync(string tokenHash, DateTime now)
    {
        await context.WaitingListEntries
            .Where(x => x.ConfirmationTokenHash == tokenHash && x.ConfirmedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.ConfirmedAt, now));

        return await context.WaitingListEntries.AsNoTracking()
            .FirstOrDefaultAsync(x => x.ConfirmationTokenHash == tokenHash);
    }

    public async Task<bool> DeleteByTokenAsync(string tokenHash) =>
        await context.WaitingListEntries.Where(x => x.ConfirmationTokenHash == tokenHash).ExecuteDeleteAsync() == 1;

    public async Task<bool> DeleteAsync(Guid publicId) =>
        await context.WaitingListEntries.Where(x => x.PublicId == publicId).ExecuteDeleteAsync() == 1;

    public async Task DeleteByEmailAsync(string email)
    {
        var address = email.Trim().ToLowerInvariant();

        await context.WaitingListEntries.Where(x => x.Email.ToLower() == address).ExecuteDeleteAsync();
    }

    public async Task MarkInvitedAsync(string email, DateTime now)
    {
        var address = email.Trim().ToLowerInvariant();

        await context.WaitingListEntries
            .Where(x => x.Email.ToLower() == address)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.InvitedAt, now));
    }

    private static bool IsUniqueViolation(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
}
