using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>
///     Intent to run the customer billing pass once (FR-BI-20): every time-driven step of a customer account's
///     lapse — a free grant that ended, a grace period that ended, the deletion of a suspended account's scopes —
///     and the notices that go with them.
/// </summary>
/// <remarks>
///     Carries no data, and is dispatched by the hourly scheduled pass rather than by a caller: the periods come
///     from <c>BillingOptions</c> and the time from the injected <see cref="TimeProvider" />. The audit entry it
///     produces is an anonymous write; each change of status it makes is audited as its own entry, on its account.
/// </remarks>
public class RunCustomerBillingCommand : BaseCommand;
