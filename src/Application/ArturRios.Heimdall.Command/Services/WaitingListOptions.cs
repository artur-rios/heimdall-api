namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     Whether the waiting list takes joins: only while <c>HEIMDALL_WAITING_LIST_URL</c> is set, since a confirmation
///     has no code to type and an entry nobody can confirm serves no purpose (AF-70f).
/// </summary>
public sealed record WaitingListOptions(bool IsOpen);
