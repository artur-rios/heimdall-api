using ArturRios.Util.Http;

namespace ArturRios.Heimdall.Shared.Messages;

public static class CustomerAccountMessageMap
{
    public static readonly IReadOnlyDictionary<string, int> StatusCodes =
        DataAccessMessageMap.CombinedWith(new Dictionary<string, int>
        {
            [CustomerAccountMessages.AccountNotActive] = HttpStatusCodes.Forbidden,
            [CustomerAccountMessages.UserLimitReached] = HttpStatusCodes.Forbidden,
            [CustomerAccountMessages.ScopeLimitReached] = HttpStatusCodes.Forbidden,
            [CustomerAccountMessages.PayerCannotBeRemoved] = HttpStatusCodes.Conflict,
            [CustomerAccountMessages.NotAccountHolder] = HttpStatusCodes.Forbidden,
            [CustomerAccountMessages.OwnersNotAllowedForCustomer] = HttpStatusCodes.BadRequest
        });
}
