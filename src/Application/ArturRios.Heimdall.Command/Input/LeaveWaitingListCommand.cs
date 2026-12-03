using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>UC-71: leave the waiting list with the token from its email.</summary>
public class LeaveWaitingListCommand : BaseCommand
{
    public string? Token { get; set; }
}
