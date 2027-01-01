using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Email;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Util.Random;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     Default <see cref="IPasswordResetService" /> (UC-12 steps 3 and 4, FR-PR-02): builds a
///     random, time-limited <see cref="PasswordResetToken" />, persists it, then delegates delivery
///     to the configured <see cref="IPasswordResetSender" />. A token the database did not store is not
///     delivered: the write's errors are handed back instead (<see cref="LinkIssueResult" />, #394).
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
    public async Task<LinkIssueResult> IssueAndSendAsync(Person person)
    {
        var (token, errors) = await IssueAsync(person);

        if (token is null)
        {
            return new LinkIssueResult(errors);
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
                .Select(scope => new { scope.PasswordResetUrl, scope.EmailSenderAddress, scope.EmailSenderName, scope.PublicId })
                .FirstOrDefaultAsync();

            linkBase = settings?.PasswordResetUrl;
            from = SenderOf(settings?.EmailSenderAddress, settings?.EmailSenderName, settings?.PublicId);
        }

        await sender.SendAsync(person.Email, token, linkBase, from);

        return LinkIssueResult.Sent;
    }

    /// <remarks>
    ///     The sender is the scope's whoever owns it: only a System Admin may set it (FR-SR-16). The link is
    ///     another matter. Any owner may set it, so with a second live owner it could be a page that owner
    ///     controls, and following it would hand them this admin's token, and with it whatever else the
    ///     admin owns (TH-72). So the scope's link is used only while the admin is its one live owner, read
    ///     in the same query as the settings; otherwise the global one, and the recovery still works.
    /// </remarks>
    public async Task<LinkIssueResult> IssueAndSendForOwnedScopeAsync(Person admin, long scopeId)
    {
        var (token, errors) = await IssueAsync(admin);

        if (token is null)
        {
            return new LinkIssueResult(errors);
        }

        var settings = await scopeReader.Query()
            .Where(scope => scope.Id == scopeId)
            .Select(scope => new
            {
                scope.PasswordResetUrl,
                scope.EmailSenderAddress,
                scope.EmailSenderName,
                scope.PublicId,
                LiveOwners = scope.Owners.Count(owner => !owner.Person.IsDeleted),
                OwnedByAdmin = scope.Owners.Any(owner => owner.PersonId == admin.Id)
            })
            .FirstOrDefaultAsync();

        var soleOwner = settings is { LiveOwners: 1, OwnedByAdmin: true };

        await sender.SendAsync(
            admin.Email,
            token,
            soleOwner ? settings!.PasswordResetUrl : null,
            SenderOf(settings?.EmailSenderAddress, settings?.EmailSenderName, settings?.PublicId));

        return LinkIssueResult.Sent;
    }

    /// <summary>
    ///     Stores a new token for <paramref name="person" />: the token to mail, or no token and the errors of
    ///     the write that did not store it.
    /// </summary>
    private async Task<(string? Token, IReadOnlyList<string> Errors)> IssueAsync(Person person)
    {
        var token = CustomRandom.Text(new RandomStringOptions
        {
            Length = 48,
            IncludeLowercase = true,
            IncludeUppercase = true,
            IncludeDigits = true,
            IncludeSpecialCharacters = false
        });

        var creation = await tokenWriter.CreateAsync(new PasswordResetToken
        {
            PersonId = person.Id,
            TokenHash = SingleUseTokenHash.Of(token),
            ExpiresAt = DateTime.UtcNow.Add(options.TokenLifetime),
            Used = false
        });

        return creation.Success ? (token, []) : (null, [.. creation.Errors]);
    }

    private static EmailSender? SenderOf(string? address, string? name, Guid? scopePublicId) =>
        address is null && name is null ? null : new EmailSender(address, name, scopePublicId);
}
