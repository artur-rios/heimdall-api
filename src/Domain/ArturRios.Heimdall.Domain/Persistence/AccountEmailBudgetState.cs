using ArturRios.Heimdall.Domain.Entities;

namespace ArturRios.Heimdall.Domain.Persistence;

/// <summary>
///     A person's account-email budget (FR-PE-16) at one moment: the three columns a reservation writes
///     together. Two of them say which reservation a request gives back, and to what: the budget as the
///     reservation left it, and as it found it (<see cref="IAtomicWrites.TryReturnAccountEmailAsync" />).
/// </summary>
/// <param name="Sent"><see cref="Person.AccountEmailsSent" />.</param>
/// <param name="WindowEndsAt"><see cref="Person.AccountEmailWindowEndsAt" />.</param>
/// <param name="LastSentAt"><see cref="Person.AccountEmailLastSentAt" />.</param>
public readonly record struct AccountEmailBudgetState(int Sent, DateTime? WindowEndsAt, DateTime? LastSentAt)
{
    /// <summary>The budget as <paramref name="person" />'s instance holds it.</summary>
    public static AccountEmailBudgetState Of(Person person) =>
        new(person.AccountEmailsSent, person.AccountEmailWindowEndsAt, person.AccountEmailLastSentAt);
}
