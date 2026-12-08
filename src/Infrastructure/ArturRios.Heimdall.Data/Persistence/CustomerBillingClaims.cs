using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Domain.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Data.Persistence;

/// <summary>
///     <see cref="ICustomerBillingClaims" /> on PostgreSQL: a session-level advisory lock,
///     <c>pg_try_advisory_lock(<see cref="ClaimClass" />, account id)</c>, on the context's connection, which is kept
///     open while the claim is held and released with <c>pg_advisory_unlock</c>.
/// </summary>
/// <remarks>
///     <para>
///         <b>Session-level, not transaction-level.</b> The claim must outlast the provider's call, which happens
///         outside any transaction, and then the transaction that writes. A transaction-level lock would end before
///         the call or keep a transaction open across it.
///     </para>
///     <para>
///         <b>The key.</b> The two-key form, whose key space doesn't overlap the single key
///         <see cref="InvariantLocks.SystemAdminSetKey" /> uses. The account id is folded to 32 bits: two accounts
///         whose ids agree there share a claim, which only makes one of them wait for the next run, never act twice.
///     </para>
///     <para>
///         <b>When the release fails.</b> A connection that is gone took its session's locks with it. One returned
///         to Npgsql's pool without the release is reset (<c>DISCARD ALL</c>, which unlocks every advisory lock)
///         before its next use, or closed after its idle lifetime; until then another instance only skips that
///         account, and the next run takes it. The runtime login may call the advisory functions: PUBLIC keeps the
///         <c>EXECUTE</c> it has on <c>pg_catalog</c>'s functions, as <see cref="InvariantLocks" /> relies on.
///     </para>
/// </remarks>
public sealed class CustomerBillingClaims(AppDbContext context) : ICustomerBillingClaims
{
    /// <summary>The first key of every claim: <c>"HBCA"</c> in ASCII (Heimdall, billing, customer account).</summary>
    public const int ClaimClass = 0x48424341;

    public async Task<IAsyncDisposable?> TryClaimAsync(long customerAccountId)
    {
        var key = unchecked((int)customerAccountId);

        // Opened here and kept open until the claim is released: a session lock lives on its connection.
        await context.Database.OpenConnectionAsync();

        try
        {
            var taken = await context.Database
                .SqlQueryRaw<bool>("""SELECT pg_try_advisory_lock({0}, {1}) AS "Value" """, ClaimClass, key)
                .ToListAsync();

            if (taken is [true])
            {
                return new Claim(context, key);
            }
        }
        catch
        {
            await context.Database.CloseConnectionAsync();
            throw;
        }

        await context.Database.CloseConnectionAsync();

        return null;
    }

    private sealed class Claim(AppDbContext context, int key) : IAsyncDisposable
    {
        private bool _released;

        public async ValueTask DisposeAsync()
        {
            if (_released)
            {
                return;
            }

            _released = true;

            try
            {
                await context.Database.ExecuteSqlRawAsync("SELECT pg_advisory_unlock({0}, {1})", ClaimClass, key);
            }
            catch
            {
                // The connection is gone, and its session's locks with it; closing it below finishes the cleanup.
            }
            finally
            {
                await context.Database.CloseConnectionAsync();
            }
        }
    }
}
