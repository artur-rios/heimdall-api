using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Email;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Util.Random;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     Default <see cref="IPasswordResetService" /> (UC-12 steps 3 and 4, FR-PR-02): builds a
///     random, time-limited <see cref="PasswordResetToken" />, persists it, then delegates delivery
///     to the configured <see cref="IPasswordResetSender" />.
/// </summary>
/// <remarks>
///     <para>
///         The options ask for letters and digits only, matching <see cref="EmailVerificationService" />.
///         As of ArturRios.Util 1.5.0 <c>CustomRandom.Text</c> honours those flags for every character,
///         so the token is alphanumeric — and therefore URL-safe — throughout. The sender still escapes
///         the token before putting it in a link; nothing depends on that escaping being a no-op.
///     </para>
///     <para>
///         Secrecy comes from the source and the length: <c>CustomRandom.Text</c> draws from
///         <c>RandomNumberGenerator</c>, and 48 alphanumeric characters are far past guessing range
///         within the token's one-hour life.
///     </para>
/// </remarks>
public class PasswordResetService(
    IAsyncRepository<PasswordResetToken, long> tokenWriter,
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IPasswordResetSender sender,
    PasswordResetOptions options)
    : IPasswordResetService
{
    public async Task IssueAndSendAsync(Person person)
    {
        var token = CustomRandom.Text(new RandomStringOptions
        {
            Length = 48,
            IncludeLowercase = true,
            IncludeUppercase = true,
            IncludeDigits = true,
            IncludeSpecialCharacters = false
        });

        await tokenWriter.CreateAsync(new PasswordResetToken
        {
            PersonId = person.Id,
            TokenHash = SingleUseTokenHash.Of(token),
            ExpiresAt = DateTime.UtcNow.Add(options.TokenLifetime),
            Used = false
        });

        // The person's scope may point the link at its own client application. An administrator has
        // no scope, and a scope with no link set leaves this null: both take the global setting.
        // FR-SR-17: so may it choose the sender, read in the same query.
        string? linkBase = null;
        EmailSender? from = null;

        if (person.ScopeId is { } scopeId)
        {
            var settings = await scopeReader.Query()
                .Where(scope => scope.Id == scopeId)
                .Select(scope => new { scope.PasswordResetUrl, scope.EmailSenderAddress, scope.EmailSenderName, scope.PublicId })
                .FirstOrDefaultAsync();

            linkBase = settings?.PasswordResetUrl;
            from = settings is null || (settings.EmailSenderAddress is null && settings.EmailSenderName is null)
                ? null
                : new EmailSender(settings.EmailSenderAddress, settings.EmailSenderName, settings.PublicId);
        }

        await sender.SendAsync(person.Email, token, linkBase, from);
    }
}
