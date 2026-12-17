using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Email;
using ArturRios.Heimdall.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Services;

/// <summary>Reads a scope's sender from its row (FR-SR-16, FR-SR-17).</summary>
public class ScopeEmailSenders(
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IAsyncReadOnlyRepository<Person, long> personReader) : IScopeEmailSenders
{
    public async Task<EmailSender?> ForScopeAsync(long scopeId, CancellationToken cancellationToken = default)
    {
        var sender = await scopeReader.Query()
            .Where(scope => scope.Id == scopeId)
            .Select(scope => new { scope.EmailSenderAddress, scope.EmailSenderName, scope.PublicId })
            .FirstOrDefaultAsync(cancellationToken);

        return sender is null || (sender.EmailSenderAddress is null && sender.EmailSenderName is null)
            ? null
            : new EmailSender(sender.EmailSenderAddress, sender.EmailSenderName, sender.PublicId);
    }

    public Task<EmailSender?> ForPersonAsync(Person person, CancellationToken cancellationToken = default) =>
        person.ScopeId is { } scopeId ? ForScopeAsync(scopeId, cancellationToken) : Task.FromResult<EmailSender?>(null);

    public async Task<EmailSender?> ForPersonIdAsync(long personId, CancellationToken cancellationToken = default)
    {
        var scopeId = await personReader.Query()
            .Where(person => person.Id == personId)
            .Select(person => person.ScopeId)
            .FirstOrDefaultAsync(cancellationToken);

        return scopeId is { } id ? await ForScopeAsync(id, cancellationToken) : null;
    }
}
