using System.Text.Json.Serialization;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>UC-81: a System Admin ends an account's free plan, which leaves it without a plan.</summary>
public class EndComplimentaryPlanCommand : BaseCommand
{
    [JsonIgnore]
    public Guid AccountId { get; set; }
}
