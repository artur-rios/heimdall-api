using ArturRios.Heimdall.Shared.Security;
using ArturRios.Mediator.Query;

namespace ArturRios.Heimdall.Query.Input;

/// <summary>
///     What deleting or erasing a person would take with them: the caller's own when <see cref="PersonId" /> is
///     null, anybody's for a System Admin.
/// </summary>
public class GetDeletionImpactQuery : BaseQuery, IActorScoped
{
    public Guid? PersonId { get; init; }

    /// <summary>The preview of a permanent deletion (UC-10) rather than a logical one.</summary>
    public bool Permanent { get; init; }

    public Guid ActingPersonId { get; set; }

    public int ActingRole { get; set; }
}
