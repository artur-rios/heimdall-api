using System.Text.Json.Serialization;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>UC-80: a System Admin puts an account on a free plan, until <see cref="Until" /> or with no end.</summary>
public class GrantComplimentaryPlanCommand : BaseCommand
{
    [JsonIgnore]
    public Guid AccountId { get; set; }

    /// <summary>The plan's code: <c>starter</c>, <c>growth</c> or <c>scale</c>.</summary>
    public string? Plan { get; init; }

    public DateTime? Until { get; init; }
}
