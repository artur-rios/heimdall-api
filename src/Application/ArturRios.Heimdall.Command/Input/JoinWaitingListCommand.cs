using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>UC-70: leave an address on Heimdall's waiting list.</summary>
public class JoinWaitingListCommand : BaseCommand
{
    public string? Email { get; set; }
}
