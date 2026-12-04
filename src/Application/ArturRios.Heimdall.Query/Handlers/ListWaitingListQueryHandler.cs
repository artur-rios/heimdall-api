using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Query.Input;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Mediator.Query.Interfaces;
using ArturRios.Output;
using FluentValidation;

namespace ArturRios.Heimdall.Query.Handlers;

/// <summary>
///     UC-72 (FR-WL-06): confirmed entries by default, unconfirmed with <c>confirmed=false</c>, oldest first with the
///     internal id as tiebreaker. The role gate is the controller's.
/// </summary>
public class ListWaitingListQueryHandler(
    IAsyncReadOnlyRepository<WaitingListEntry, long> entryReader,
    IValidator<ListWaitingListQuery> validator)
    : IPaginatedQueryHandlerAsync<ListWaitingListQuery, WaitingListEntryOutput>
{
    public async Task<PaginatedOutput<WaitingListEntryOutput>> HandleAsync(
        ListWaitingListQuery query, CancellationToken cancellationToken = default)
    {
        var output = PaginatedOutput<WaitingListEntryOutput>.New;
        var validation = await validator.ValidateAsync(query, cancellationToken);

        if (!validation.IsValid)
        {
            return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
        }

        var confirmed = query.Confirmed ?? true;

        var entries = entryReader.Query().Where(x => (x.ConfirmedAt != null) == confirmed);

        if (query.Invited is { } invited)
        {
            entries = entries.Where(x => (x.InvitedAt != null) == invited);
        }

        var projected = entries
            .OrderBy(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .Select(x => new WaitingListEntryOutput
            {
                Id = x.PublicId,
                Email = x.Email,
                JoinedAt = x.CreatedAt,
                ConfirmedAt = x.ConfirmedAt,
                InvitedAt = x.InvitedAt
            });

        return await projected.PaginateAsync(
            query.PageNumber, query.PageSize, orderBy: null, cancellationToken: cancellationToken);
    }
}
