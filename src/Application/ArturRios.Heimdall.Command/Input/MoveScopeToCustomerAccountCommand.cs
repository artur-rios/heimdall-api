using System.Text.Json.Serialization;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>
///     UC-82: a System Admin bills a frozen scope — one whose account has lost its holder or its plan — to the
///     account of one of its owners.
/// </summary>
public class MoveScopeToCustomerAccountCommand : BaseCommand
{
    [JsonIgnore]
    public Guid ScopeId { get; set; }

    /// <summary>The public id of the account to bill the scope to.</summary>
    public Guid AccountId { get; init; }
}
