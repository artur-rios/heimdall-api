using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Email;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Util.Random;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     Default <see cref="IEmailVerificationService" />: builds a random, time-limited
///     <see cref="EmailVerificationToken" />, persists it, then delegates delivery to the configured
///     <see cref="IEmailVerificationSender" />. A send failure does not undo the created person — the
///     persisted token can be re-sent later (UC-15). A token the database did not store is not delivered:
///     the write's errors are handed back instead (<see cref="LinkIssueResult" />, #394).
/// </summary>
/// <remarks>
///     <para>
///         The token matches <see cref="PasswordResetService" />: 48 letters and digits drawn from
///         <c>RandomNumberGenerator</c> by <c>CustomRandom.Text</c>. As of ArturRios.Util 1.5.0 the
///         character-set flags are honoured for every character, so the token is alphanumeric — and
///         therefore URL-safe — throughout.
///     </para>
///     <para>
///         <b>A replacement is one transaction</b> (<see cref="ReissueAndSendAsync" />, #405). The two requests
///         that send a person's link again (UC-15, UC-51) used to retire the earlier links and then have the new
///         token stored, each write committed on its own, so a token that could not be stored left the person
///         with no link that worked: the old ones retired, the new one neither stored nor mailed, and for their
///         own request the account-email cooldown (FR-PE-16) between them and another try. Now either the new
///         link replaces the earlier ones or the earlier ones stand, and the link is mailed only once both are
///         committed.
///     </para>
///     <para>
///         <b>One replacement of a person's links at a time</b> (#428). Two replacements at the same moment
///         each read the person's live links before the other had stored its own, so each retired what it saw
///         and stored one, and the person held two live links: an administrator's send beside another's, whose
///         cooldown is best effort (UC-51), or beside the person's own request, which that cooldown does not
///         count (FR-EV-07). The replacement now takes the lock of the person's links first in its transaction
///         (<see cref="IAtomicWrites.LockEmailVerificationLinksAsync" />), so the second waits for the first
///         to commit, reads the link it stored and retires it. Both links are still mailed, and the later one
///         is the one that works, as when the two requests come one after the other.
///     </para>
///     <para>
///         <b>Its locks.</b> That lock, which no other transaction takes and which is asked for holding
///         nothing. Then the person's live links in ascending id order (#383), each when its retirement is
///         written, then the insert, whose foreign key takes a key-share lock on the person's row. That is the
///         order a hard delete of the person or of their scope takes them in, links before the person
///         (<see cref="IScopeCascades" />, "Why dependents first" and "An insert counts as a write of the row
///         it references"), so the two wait for each other at a link, neither holding what the other asks for
///         next. The person's row is not locked first, as a two-factor configuration's is before its codes
///         (<see cref="TwoFactorEmailCodeIssuer" />): a link is deleted before its person, a code after its
///         configuration, and a transaction that held the person and waited for a link would meet the hard
///         delete holding the link and waiting for the person. That is why two replacements meet at a lock of
///         their own and not at the person's row. The transaction opens and ends here: a caller must not hold
///         one of its own (<see cref="IWriteTransactions" />), and neither of the two does.
///     </para>
/// </remarks>
public class EmailVerificationService(
    IAsyncRepository<EmailVerificationToken, long> tokenWriter,
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IEmailVerificationSender sender,
    EmailVerificationOptions options,
    IWriteTransactions transactions,
    IAtomicWrites atomicWrites)
    : IEmailVerificationService
{
    public async Task<LinkIssueResult> IssueAndSendAsync(Person person)
    {
        var token = NewToken();
        var creation = await tokenWriter.CreateAsync(RowOf(person, token));

        // A link whose token is not stored would be refused when followed (AF-14c): it is not mailed.
        if (!creation.Success)
        {
            return new LinkIssueResult([.. creation.Errors]);
        }

        await SendAsync(person, token);

        return LinkIssueResult.Sent;
    }

    public async Task<LinkIssueResult> ReissueAndSendAsync(Person person)
    {
        var token = NewToken();

        // The earlier links are retired and the new one stored together or not at all (#405): leaving the
        // transaction by a return or an exception before the commit rolls it back, and the links the person
        // holds stay the live ones.
        await using (var transaction = await transactions.BeginAsync())
        {
            // Before the links are read (#428): another replacement of this person's links waits here until this
            // one is committed, and then reads, and retires, the link this one stored. Taken holding nothing.
            await atomicWrites.LockEmailVerificationLinksAsync(person.Id);

            // The links first, by id, as the retirement reads them (#383), and the insert after: the order a hard
            // delete takes a person's links and then the person in (IScopeCascades).
            var retirement = await EmailVerificationTokenRetirement.RetireLiveAsync(
                tokenWriter, tokenWriter, person.Id, DateTime.UtcNow);

            if (retirement is not null)
            {
                return new LinkIssueResult([.. retirement]);
            }

            var creation = await tokenWriter.CreateAsync(RowOf(person, token));

            if (!creation.Success)
            {
                return new LinkIssueResult([.. creation.Errors]);
            }

            await transaction.CommitAsync();
        }

        // Only now, with the new token stored and the earlier links retired for good: a link mailed before the
        // commit could be one the database then dropped (#394), beside links it had not retired after all.
        await SendAsync(person, token);

        return LinkIssueResult.Sent;
    }

    private static string NewToken() => CustomRandom.Text(new RandomStringOptions
    {
        Length = 48,
        IncludeLowercase = true,
        IncludeUppercase = true,
        IncludeDigits = true,
        IncludeSpecialCharacters = false
    });

    private EmailVerificationToken RowOf(Person person, string token) => new()
    {
        PersonId = person.Id,
        TokenHash = SingleUseTokenHash.Of(token),
        ExpiresAt = DateTime.UtcNow.Add(options.TokenLifetime),
        Used = false
    };

    private async Task SendAsync(Person person, string token)
    {
        // The person's scope may point the link at its own client application. An administrator has
        // no scope, and a scope with no link set leaves this null: both take the global setting.
        // FR-SR-17: so may it choose the sender, read in the same query.
        string? linkBase = null;
        EmailSender? from = null;

        if (person.ScopeId is { } scopeId)
        {
            var settings = await scopeReader.Query()
                .Where(scope => scope.Id == scopeId)
                .Select(scope => new { scope.EmailVerificationUrl, scope.EmailSenderAddress, scope.EmailSenderName, scope.PublicId })
                .FirstOrDefaultAsync();

            linkBase = settings?.EmailVerificationUrl;
            from = settings is null || (settings.EmailSenderAddress is null && settings.EmailSenderName is null)
                ? null
                : new EmailSender(settings.EmailSenderAddress, settings.EmailSenderName, settings.PublicId);
        }

        await sender.SendAsync(person.Email, token, linkBase, from);
    }
}
