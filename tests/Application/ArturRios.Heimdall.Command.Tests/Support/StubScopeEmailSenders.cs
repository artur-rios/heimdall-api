using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Email;
using ArturRios.Heimdall.Domain.Entities;

namespace ArturRios.Heimdall.Command.Tests.Support;

/// <summary>Answers one sender for every scope and every person with a scope, and records who was asked about.</summary>
internal sealed class StubScopeEmailSenders(EmailSender? sender = null) : IScopeEmailSenders
{
    public static StubScopeEmailSenders None { get; } = new();

    public List<long> PersonIdsAsked { get; } = [];

    public List<CancellationToken> TokensAsked { get; } = [];

    public Task<EmailSender?> ForScopeAsync(long scopeId, CancellationToken cancellationToken = default) =>
        Task.FromResult(sender);

    public Task<EmailSender?> ForPersonAsync(Person person, CancellationToken cancellationToken = default) =>
        Task.FromResult(person.ScopeId is null ? null : sender);

    public Task<EmailSender?> ForPersonIdAsync(long personId, CancellationToken cancellationToken = default)
    {
        PersonIdsAsked.Add(personId);
        TokensAsked.Add(cancellationToken);

        return Task.FromResult(sender);
    }
}
