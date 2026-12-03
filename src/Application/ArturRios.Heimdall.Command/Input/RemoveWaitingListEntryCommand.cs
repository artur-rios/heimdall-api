using System.Text.Json.Serialization;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>UC-73: a System Admin removes a waiting-list entry.</summary>
public class RemoveWaitingListEntryCommand : BaseCommand
{
    [JsonIgnore]
    public Guid EntryId { get; set; }
}
