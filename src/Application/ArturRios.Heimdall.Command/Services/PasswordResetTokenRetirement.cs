using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     Retires a person's outstanding password-reset links when their address changes (UC-08,
///     FR-PE-17): a reset link was mailed to the address being replaced, and it would otherwise let
///     whoever reads that mailbox set the password for the rest of its lifetime. The counterpart of
///     <see cref="EmailVerificationTokenRetirement" />, and it leaves the same things alone. A reset
///     retires the person's other links itself, in the transaction that writes the password (UC-13
///     step 4, #427: <c>IAtomicWrites.RetireLivePasswordResetTokensAsync</c>).
/// </summary>
/// <remarks>
///     <para>
///         Already-expired tokens are left alone — AF-13a refuses them either way, and rewriting them
///         would only make a dead token report a different reason for being dead — and another person's
///         tokens are never touched.
///     </para>
///     <para>
///         <b>In ascending id order</b> (#383). Each token is its own write, so inside a caller's
///         transaction, as UC-13's retirement ran until #427, the rows are locked one after another. Read
///         with no order they came as the table stores them, which is not the order of their ids, while the
///         hard delete of the person (UC-10) removes the same rows by id: each could hold one and wait for
///         the other, and PostgreSQL ended one with <c>40P01</c>. By id is the order every write takes a
///         person's links in (<c>IScopeCascades</c>).
///     </para>
/// </remarks>
public static class PasswordResetTokenRetirement
{
    /// <summary>
    ///     Marks every live (unused, unexpired at <paramref name="now" />) reset token of the person
    ///     with internal id <paramref name="personId" /> as used, in ascending id order.
    /// </summary>
    /// <returns>The update errors of the first failed write, or <c>null</c> when all succeeded.</returns>
    public static async Task<IEnumerable<string>?> RetireLiveAsync(
        IAsyncReadOnlyRepository<PasswordResetToken, long> tokenReader,
        IAsyncRepository<PasswordResetToken, long> tokenWriter,
        long personId,
        DateTime now)
    {
        // By id (#383): with no order the rows come as the table stores them.
        var live = await tokenReader.Query()
            .Where(x => x.PersonId == personId && !x.Used && x.ExpiresAt > now)
            .OrderBy(x => x.Id)
            .ToListAsync();

        foreach (var outstanding in live)
        {
            outstanding.Used = true;

            var update = await tokenWriter.UpdateAsync(outstanding);

            if (!update.Success)
            {
                return update.Errors;
            }
        }

        return null;
    }
}
