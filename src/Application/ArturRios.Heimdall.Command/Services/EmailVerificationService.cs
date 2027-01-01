using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Email;
using ArturRios.Heimdall.Domain.Entities;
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
///     The token matches <see cref="PasswordResetService" />: 48 letters and digits drawn from
///     <c>RandomNumberGenerator</c> by <c>CustomRandom.Text</c>. As of ArturRios.Util 1.5.0 the
///     character-set flags are honoured for every character, so the token is alphanumeric — and
///     therefore URL-safe — throughout.
/// </remarks>
public class EmailVerificationService(
    IAsyncRepository<EmailVerificationToken, long> tokenWriter,
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IEmailVerificationSender sender,
    EmailVerificationOptions options)
    : IEmailVerificationService
{
    public async Task<LinkIssueResult> IssueAndSendAsync(Person person)
    {
        var token = CustomRandom.Text(new RandomStringOptions
        {
            Length = 48,
            IncludeLowercase = true,
            IncludeUppercase = true,
            IncludeDigits = true,
            IncludeSpecialCharacters = false
        });

        var creation = await tokenWriter.CreateAsync(new EmailVerificationToken
        {
            PersonId = person.Id,
            TokenHash = SingleUseTokenHash.Of(token),
            ExpiresAt = DateTime.UtcNow.Add(options.TokenLifetime),
            Used = false
        });

        // A link whose token is not stored would be refused when followed (AF-14c): it is not mailed.
        if (!creation.Success)
        {
            return new LinkIssueResult([.. creation.Errors]);
        }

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

        return LinkIssueResult.Sent;
    }
}
