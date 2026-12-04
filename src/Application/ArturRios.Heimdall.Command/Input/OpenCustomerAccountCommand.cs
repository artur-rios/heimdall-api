using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>
///     UC-80: a System Admin opens a customer account for a live Scope Admin, on a free plan when
///     <see cref="Plan" /> is given (until <see cref="Until" />, or with no end), without a plan otherwise.
/// </summary>
public class OpenCustomerAccountCommand : BaseCommand
{
    public Guid PersonId { get; init; }

    /// <summary>The plan's code: <c>starter</c>, <c>growth</c> or <c>scale</c>.</summary>
    public string? Plan { get; init; }

    public DateTime? Until { get; init; }
}
