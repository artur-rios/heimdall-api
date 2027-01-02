using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Util.Random;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Services;

/// <inheritdoc cref="ITwoFactorEmailCodeIssuer" />
/// <remarks>
///     <para>
///         <b>The retirement and the new code are one transaction</b> (#403). Each write used to commit on its
///         own, so a code that could not be stored left the one the person held retired and nothing in its
///         place: at a sign-in they had to spend one of the challenge's three reissues (FR-2F-13) to get
///         another, and at a setup they waited out the account-email cooldown (FR-PE-16). Now either the new
///         code replaces the old ones or the old ones stand, and there is never more than one live code for a
///         configuration either way.
///     </para>
///     <para>
///         <b>Its locks.</b> The configuration's row first (<see cref="IAtomicWrites.LockTwoFactorAuthAsync" />),
///         then the outstanding codes in ascending id order, then the insert, which asks only for a key-share
///         lock on the configuration already held. That is the order a delete of the configuration takes them
///         in, and the confirmation of a setup (<see cref="IScopeCascades" />, "Where a parent goes first"), so
///         the transaction waits for those at the configuration, holding nothing they ask for. It opens and
///         ends here: a caller must not hold a transaction of its own
///         (<see cref="IWriteTransactions" />), and none of the three does. The code is hashed before it opens,
///         so no lock is held for an Argon2id derivation.
///     </para>
/// </remarks>
public class TwoFactorEmailCodeIssuer(
    IAsyncReadOnlyRepository<TwoFactorEmailCode, long> emailCodeReader,
    IAsyncRepository<TwoFactorEmailCode, long> emailCodeWriter,
    ITwoFactorEmailSender emailSender,
    IScopeEmailSenders scopeEmailSenders,
    IAtomicWrites atomicWrites,
    IWriteTransactions transactions) : ITwoFactorEmailCodeIssuer
{
    private const int CodeLength = 6;

    public Task<IEnumerable<string>?> ReissueAsync(TwoFactorAuth twoFactorAuth, string email,
        CancellationToken cancellationToken = default) =>
        ReissueAsync(twoFactorAuth, email, static () => { }, cancellationToken);

    public async Task<IEnumerable<string>?> ReissueAsync(TwoFactorAuth twoFactorAuth, string email,
        Action handingOver, CancellationToken cancellationToken = default)
    {
        var code = CustomRandom.Text(new RandomStringOptions
        {
            Length = CodeLength,
            IncludeDigits = true,
            IncludeLowercase = false,
            IncludeUppercase = false,
            IncludeSpecialCharacters = false
        });

        // Under the process-wide Argon2id bound (TH-03), as every derivation on a request path is. Before the
        // transaction, so its locks are held for the writes alone.
        var (codeHash, salt) = await PasswordHashGate.Shared.EncodeWithRandomSaltAsync(code);

        // The outstanding codes are retired and the new one stored together or not at all (#403): leaving the
        // transaction by a return or an exception before the commit rolls it back, and the code the person
        // holds stays the live one.
        await using (var transaction = await transactions.BeginAsync())
        {
            // The configuration's row first: a delete of the configuration takes it and then its codes, so
            // this takes it before it writes one (the write order, IScopeCascades).
            await atomicWrites.LockTwoFactorAuthAsync(twoFactorAuth);

            var retirement = await RetireOutstandingAsync(twoFactorAuth.Id);

            if (retirement is not null)
            {
                return retirement;
            }

            var creation = await emailCodeWriter.CreateAsync(new TwoFactorEmailCode
            {
                TwoFactorAuthId = twoFactorAuth.Id,
                CodeHash = codeHash,
                Salt = salt,
                ExpiresAt = DateTime.UtcNow.Add(TwoFactorLifetimes.EmailCode),
                Used = false
            }, cancellationToken);

            if (!creation.Success)
            {
                return creation.Errors;
            }

            await transaction.CommitAsync();
        }

        // FR-SR-17: a User's code comes from their scope's sender, an administrator's from Heimdall's.
        var sender = await scopeEmailSenders.ForPersonIdAsync(twoFactorAuth.PersonId, cancellationToken);

        // The code is stored and its sender read: the next thing done with it is the hand-over. A failure up
        // to here mailed nothing, stored code or not (#414, #420); one from here on is the sender's.
        handingOver();

        // Delivery is attempted only after the code is persisted, and its outcome is deliberately
        // not reported. A caller who receives nothing asks for another (UC-46) or logs in again;
        // telling them the send failed would say something about the address, and telling them it
        // succeeded would not be true of the inbox anyway.
        await emailSender.SendAsync(email, code, sender);

        return null;
    }

    public async Task<IEnumerable<string>?> RetireOutstandingAsync(long twoFactorAuthId)
    {
        var now = DateTime.UtcNow;

        var live = await emailCodeReader.Query()
            .Where(x => x.TwoFactorAuthId == twoFactorAuthId && !x.Used && x.ExpiresAt > now)
            // By id, the one order several rows of a kind are written in (IScopeCascades, #383).
            .OrderBy(x => x.Id)
            .ToListAsync();

        foreach (var outstanding in live)
        {
            outstanding.Used = true;

            var retirement = await emailCodeWriter.UpdateAsync(outstanding);

            if (!retirement.Success)
            {
                return retirement.Errors;
            }
        }

        return null;
    }
}
