using ArturRios.Mediator.Query;

namespace ArturRios.Heimdall.Query.Input;

/// <summary>
///     Request to read Heimdall's own registration mode (UC-63 step 1, FR-RI-06). Only a System Admin sends
///     it, which the controller's role requirement holds. The pagination members inherited from
///     <see cref="BaseQuery" /> are unused.
/// </summary>
public class GetHeimdallRegistrationModeQuery : BaseQuery;
