using ArturRios.Mediator.Query;

namespace ArturRios.Heimdall.Query.Input;

/// <summary>Asks for a target's registration mode (FR-RI-19): a scope's, or Heimdall's when no scope is named.</summary>
public class GetRegistrationModeQuery : BaseQuery
{
    public Guid? ScopeId { get; init; }
}
