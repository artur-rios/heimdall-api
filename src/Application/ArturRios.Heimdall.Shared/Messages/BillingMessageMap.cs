using ArturRios.Util.Http;

namespace ArturRios.Heimdall.Shared.Messages;

public static class BillingMessageMap
{
    public static readonly IReadOnlyDictionary<string, int> StatusCodes =
        DataAccessMessageMap.CombinedWith(new Dictionary<string, int>
        {
            // UC-79: the provider's webhook.
            [BillingMessages.EventReceived] = HttpStatusCodes.Ok,
            [BillingMessages.UnknownProvider] = HttpStatusCodes.NotFound,
            [BillingMessages.InvalidSignature] = HttpStatusCodes.Unauthorized,
            [BillingMessages.EventUnreadable] = HttpStatusCodes.BadRequest,
            // AF-79a: billing off.
            [CustomerAccountMessages.BillingUnavailable] = HttpStatusCodes.ServiceUnavailable
        });
}
