using System.Text.Json.Serialization;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>
///     Intent to create a new scope (UC-01), designating one or more existing administrators —
///     <c>ScopeAdmin</c> or <c>SystemAdmin</c> persons — as its initial owners. Owners are
///     referenced by their <c>PublicId</c> (GUID), never by internal Id.
/// </summary>
public class CreateScopeCommand : BaseCommand, IActorScoped
{
    /// <summary>Scope display name. Required and must be unique across all scopes.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Optional description of the scope's purpose.</summary>
    public string? Description { get; init; }

    /// <summary>
    ///     Public identifiers of the persons to designate as initial owners. Each must reference an
    ///     existing, non-logically-deleted person with the <c>ScopeAdmin</c> or <c>SystemAdmin</c> role.
    ///     At least one is required from a System Admin; a customer names none, since their scope is owned by
    ///     them alone (FR-BI-04).
    /// </summary>
    public IEnumerable<Guid> OwnerIds { get; set; } = [];

    /// <summary>The caller, from their token (FR-BI-04); never bound from the request.</summary>
    [JsonIgnore]
    public Guid ActingPersonId { get; set; }

    /// <summary>The caller's role, from their token; never bound from the request.</summary>
    [JsonIgnore]
    public int ActingRole { get; set; }
}
