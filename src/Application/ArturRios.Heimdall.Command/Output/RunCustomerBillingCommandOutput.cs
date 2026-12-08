using ArturRios.Heimdall.Command.Auditing;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Output;

/// <summary>
///     What one run of the customer billing pass (<see cref="Input.RunCustomerBillingCommand" />) did. Zero
///     everywhere is an ordinary run, and every run while billing is off.
/// </summary>
public class RunCustomerBillingCommandOutput : CommandOutput, IAuditedSideEffects
{
    private readonly List<CustomerAccountTransition> _transitions = [];

    /// <summary>Free grants that ended and started their grace period (FR-BI-24).</summary>
    public int GrantsEnded { get; set; }

    /// <summary>Accounts suspended because their grace period ended (FR-BI-21).</summary>
    public int Suspended { get; set; }

    /// <summary>Accounts whose grace ended while billed for no scope, returned to <c>NoPlan</c> (FR-BI-21).</summary>
    public int ReturnedToNoPlan { get; set; }

    /// <summary>Scopes hard-deleted with their suspended account's deletion (FR-BI-23).</summary>
    public int ScopesDeleted { get; set; }

    /// <summary>Suspended accounts whose billed scopes were deleted and which returned to <c>NoPlan</c> (FR-BI-23).</summary>
    public int DeletionsCompleted { get; set; }

    /// <summary>Notices recorded and accepted by the mail sender.</summary>
    public int NoticesSent { get; set; }

    /// <summary>Notices recorded whose send failed: they stay recorded and are not sent again.</summary>
    public int NoticeFailures { get; set; }

    /// <summary>
    ///     Accounts left <c>PastDue</c> because their subscription couldn't be canceled at the provider: the run fails,
    ///     and the next one retries them.
    /// </summary>
    public int CancelFailures { get; set; }

    /// <summary>
    ///     Accounts restored (an active event, a grant) while their subscription was being canceled: the provider
    ///     canceled it all the same, so the operator must act. The run fails.
    /// </summary>
    public int CanceledButRestored { get; set; }

    /// <summary>Accounts whose step threw: skipped, logged, and retried by the next run.</summary>
    public int AccountsFailed { get; set; }

    /// <summary>The changes of status the run committed, in order.</summary>
    internal IReadOnlyList<CustomerAccountTransition> Transitions => _transitions;

    internal void Record(Guid accountId, CustomerAccountStatuses from, CustomerAccountStatuses to) =>
        _transitions.Add(new CustomerAccountTransition(accountId, from, to));

    public IEnumerable<string> AuditedSideEffects() =>
        _transitions.Select(transition => CustomerAccountAuditActions.StatusChanged(transition.From, transition.To));

    /// <summary>Each change of status on its own account.</summary>
    public IEnumerable<AuditedSideEffect> AuditedSideEffectEntries(Guid? commandTargetId) =>
        _transitions.Select(transition => new AuditedSideEffect(
            CustomerAccountAuditActions.StatusChanged(transition.From, transition.To), transition.AccountId));

    /// <summary>
    ///     Each transition was committed on its own, so it stands, and is audited, when the run fails for another
    ///     account (ruling 9).
    /// </summary>
    public bool SideEffectsStandOnFailure() => true;
}

/// <summary>A change of status the pass committed on the account <paramref name="AccountId" /> (its public id).</summary>
internal sealed record CustomerAccountTransition(
    Guid AccountId, CustomerAccountStatuses From, CustomerAccountStatuses To);
