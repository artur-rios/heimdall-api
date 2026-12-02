using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Query.Input;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Mediator.Query.Interfaces;
using ArturRios.Output;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Query.Handlers;

/// <summary>
///     Handles <see cref="GetHeimdallRegistrationModeQuery" /> (UC-63 step 1, FR-RI-06): reads the single
///     <see cref="SystemSettings" /> row. A fresh installation answers <c>InviteOnly</c>, which the migration
///     that creates the row writes.
/// </summary>
public class GetHeimdallRegistrationModeQueryHandler(IAsyncReadOnlyRepository<SystemSettings, long> settingsReader)
    : IQueryHandlerAsync<GetHeimdallRegistrationModeQuery, HeimdallRegistrationModeOutput>
{
    public async Task<DataOutput<HeimdallRegistrationModeOutput?>> HandleAsync(
        GetHeimdallRegistrationModeQuery query, CancellationToken cancellationToken = default)
    {
        // A check constraint keeps the row the only one, and the migration writes it: its absence is a
        // damaged installation rather than a request to answer.
        var settings = await settingsReader.Query()
                           .Where(x => x.Id == SystemSettings.SingletonId)
                           .Select(x => new HeimdallRegistrationModeOutput
                           {
                               Mode = x.RegistrationMode,
                               UpdatedAt = x.UpdatedAt
                           })
                           .FirstOrDefaultAsync(cancellationToken)
                       ?? throw new InvalidOperationException("The system settings row is missing.");

        return DataOutput<HeimdallRegistrationModeOutput?>.New.WithData(settings);
    }
}
