using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Query.Input;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Mediator.Query.Interfaces;
using ArturRios.Output;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Query.Handlers;

/// <summary>
///     Handles <see cref="GetRegistrationModeQuery" /> (FR-RI-19): a live scope's registration mode,
///     <c>Closed</c> for a scope that is missing or logically deleted — alike, so the lookup cannot tell them
///     apart — and Heimdall's mode when no scope is named. It reveals nothing about any person.
/// </summary>
public class GetRegistrationModeQueryHandler(
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IAsyncReadOnlyRepository<SystemSettings, long> settingsReader)
    : IQueryHandlerAsync<GetRegistrationModeQuery, RegistrationModeOutput>
{
    public async Task<DataOutput<RegistrationModeOutput?>> HandleAsync(
        GetRegistrationModeQuery query, CancellationToken cancellationToken = default)
    {
        RegistrationModes mode;

        if (query.ScopeId is { } scopeId)
        {
            var scopeMode = await scopeReader.Query()
                .Where(x => x.PublicId == scopeId && !x.IsDeleted)
                .Select(x => (RegistrationModes?)x.RegistrationMode)
                .FirstOrDefaultAsync(cancellationToken);

            mode = scopeMode ?? RegistrationModes.Closed;
        }
        else
        {
            // The migration writes the row and a check constraint keeps it the only one, so its absence is a
            // damaged installation rather than a request to answer.
            mode = await settingsReader.Query()
                       .Where(x => x.Id == SystemSettings.SingletonId)
                       .Select(x => (RegistrationModes?)x.RegistrationMode)
                       .FirstOrDefaultAsync(cancellationToken)
                   ?? throw new InvalidOperationException("The system settings row is missing.");
        }

        return DataOutput<RegistrationModeOutput?>.New.WithData(new RegistrationModeOutput { Mode = mode });
    }
}
