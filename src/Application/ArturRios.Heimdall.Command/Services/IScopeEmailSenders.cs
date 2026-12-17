using ArturRios.Heimdall.Domain.Email;
using ArturRios.Heimdall.Domain.Entities;

namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     The sender of the emails Heimdall sends a scope's users and invitees (FR-SR-17): the scope's chosen sender, or
///     <c>null</c> for Heimdall's own — always <c>null</c> for an administrator, who has no scope.
/// </summary>
public interface IScopeEmailSenders
{
    /// <summary>The scope's sender, or <c>null</c> when it chose none or does not exist.</summary>
    Task<EmailSender?> ForScopeAsync(long scopeId, CancellationToken cancellationToken = default);

    /// <summary>The sender for a person: their scope's, or <c>null</c> for a Scope Admin or System Admin.</summary>
    Task<EmailSender?> ForPersonAsync(Person person, CancellationToken cancellationToken = default);

    /// <summary>As <see cref="ForPersonAsync" />, for a person known only by internal id.</summary>
    Task<EmailSender?> ForPersonIdAsync(long personId, CancellationToken cancellationToken = default);
}
