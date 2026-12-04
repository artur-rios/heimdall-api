using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Output;

/// <summary>The scope UC-82 moved (its <see cref="Id" /> is the audit target) and the account that now pays for it.</summary>
public class MoveScopeToCustomerAccountCommandOutput : CommandOutput
{
    public Guid Id { get; init; }

    public string Name { get; init; } = string.Empty;

    public Guid CustomerAccountId { get; init; }
}
