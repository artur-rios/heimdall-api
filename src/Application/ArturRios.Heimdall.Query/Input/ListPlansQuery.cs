using ArturRios.Mediator.Query;

namespace ArturRios.Heimdall.Query.Input;

/// <summary>
///     Request to list the public plans with the provider's prices (FR-BI-13). Anonymous. The pagination members
///     inherited from <see cref="BaseQuery" /> are unused.
/// </summary>
public class ListPlansQuery : BaseQuery;
