using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>UC-71: confirm a waiting-list entry with the token from its email.</summary>
public class ConfirmWaitingListEntryCommand : BaseCommand
{
    public string? Token { get; set; }
}
