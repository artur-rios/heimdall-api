using System.Text.Json.Serialization;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>
///     Intent to logically delete a scope (UC-04). The scope is addressed by its <c>PublicId</c>
///     (GUID), bound from the route. Setting the scope's <c>IsDeleted</c> flag cascades to its Users,
///     Google Users, and applications.
/// </summary>
public class DeleteScopeCommand : BaseCommand, IActorScoped
{
    /// <summary>Public identifier of the scope to delete (bound from the route).</summary>
    public Guid Id { get; init; }

    /// <summary>The caller, from their token (FR-BI-04); never bound from the request.</summary>
    [JsonIgnore]
    public Guid ActingPersonId { get; set; }

    /// <summary>The caller's role, from their token; never bound from the request.</summary>
    [JsonIgnore]
    public int ActingRole { get; set; }
}
