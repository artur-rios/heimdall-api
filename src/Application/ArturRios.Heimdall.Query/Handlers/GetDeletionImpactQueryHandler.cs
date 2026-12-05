using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Query.Input;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Mediator.Query.Interfaces;
using ArturRios.Output;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Query.Handlers;

/// <summary>
///     Handles <see cref="GetDeletionImpactQuery" />: the preview shown before a person deactivates or erases their
///     account, or before a System Admin deletes them, by the rule the deletions themselves apply
///     (<see cref="DeletionImpactReader" />). The route decides who may ask about whom: the caller about
///     themselves, a System Admin about anybody, a logically deleted person included.
/// </summary>
public class GetDeletionImpactQueryHandler(
    IAsyncReadOnlyRepository<Person, long> personReader,
    DeletionImpactReader impacts)
    : IQueryHandlerAsync<GetDeletionImpactQuery, DeletionImpactOutput>
{
    public async Task<DataOutput<DeletionImpactOutput?>> HandleAsync(
        GetDeletionImpactQuery query, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<DeletionImpactOutput?>.New;
        var publicId = query.PersonId ?? query.ActingPersonId;

        var personId = await personReader.Query()
            .Where(x => x.PublicId == publicId)
            .Select(x => (long?)x.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (personId is null)
        {
            // A caller who is no person — a Google User — owns no scope, so their deletion takes nothing with it.
            return query.PersonId is null
                ? output.WithData(new DeletionImpactOutput())
                : output.WithError(PersonMessages.PersonNotFound);
        }

        var impact = await impacts.ImpactAsync(personId.Value, query.Permanent, cancellationToken);

        return output.WithData(new DeletionImpactOutput
        {
            Deleted = [.. impact.Deleted.Select(Output)],
            Frozen = [.. impact.Frozen.Select(Output)],
            Blocking = [.. impact.Blocking.Select(Output)],
            SubscriptionBlocks = impact.SubscriptionBlocks
        });
    }

    private static ScopeImpactOutput Output(ScopeImpact scope) => new()
    {
        Id = scope.Id,
        Name = scope.Name,
        Users = scope.Users,
        Applications = scope.Applications,
        OtherOwners = scope.OtherOwners
    };
}
