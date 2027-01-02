using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Email;
using ArturRios.Heimdall.Domain.Entities;

namespace ArturRios.Heimdall.Command.Tests.Support;

/// <summary>The scopes' senders when they cannot be read: every lookup throws <paramref name="failure" />.</summary>
internal sealed class FailingScopeEmailSenders(Exception failure) : IScopeEmailSenders
{
    public Task<EmailSender?> ForScopeAsync(long scopeId, CancellationToken cancellationToken = default) =>
        Task.FromException<EmailSender?>(failure);

    public Task<EmailSender?> ForPersonAsync(Person person, CancellationToken cancellationToken = default) =>
        Task.FromException<EmailSender?>(failure);

    public Task<EmailSender?> ForPersonIdAsync(long personId, CancellationToken cancellationToken = default) =>
        Task.FromException<EmailSender?>(failure);
}
