using System.Text.Json.Serialization;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>
///     UC-84: a System Admin forgets an account's pending checkout, which no subscription event will settle, so its
///     holder can check out again.
/// </summary>
public class ForgetPendingCheckoutCommand : BaseCommand
{
    [JsonIgnore]
    public Guid AccountId { get; set; }
}
