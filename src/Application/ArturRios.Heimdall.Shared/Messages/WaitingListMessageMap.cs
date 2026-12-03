using ArturRios.Util.Http;

namespace ArturRios.Heimdall.Shared.Messages;

public static class WaitingListMessageMap
{
    public static readonly IReadOnlyDictionary<string, int> StatusCodes =
        DataAccessMessageMap.CombinedWith(new Dictionary<string, int>
        {
            // UC-70: one answer for every valid address (FR-WL-02), AF-70a and AF-70f.
            [WaitingListMessages.JoinAccepted] = HttpStatusCodes.Accepted,
            [WaitingListMessages.EmailInvalid] = HttpStatusCodes.BadRequest,
            [WaitingListMessages.WaitingListClosed] = HttpStatusCodes.ServiceUnavailable,
            // UC-71 and AF-71a.
            [WaitingListMessages.Confirmed] = HttpStatusCodes.Ok,
            [WaitingListMessages.Left] = HttpStatusCodes.Ok,
            [WaitingListMessages.InvalidLink] = HttpStatusCodes.BadRequest,
            // UC-73 and AF-73a.
            [WaitingListMessages.EntryRemoved] = HttpStatusCodes.Ok,
            [WaitingListMessages.EntryNotFound] = HttpStatusCodes.NotFound
        });
}
