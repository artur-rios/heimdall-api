using ArturRios.Heimdall.Command.Auditing;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Output;

/// <summary>
///     The answer to <see cref="Input.ReceiveBillingEventCommand" /> (UC-79): empty on the wire, since the provider
///     reads only the status. Its audit entry targets the account the event concerned, or nothing when it is unknown,
///     and a change of status the event made is audited as its own entry (ruling 13).
/// </summary>
/// <remarks>
///     The account and its statuses are internal, so they never reach the response or the OpenAPI document: an
///     anonymous caller learns nothing about which account an event moved.
/// </remarks>
public class ReceiveBillingEventCommandOutput : CommandOutput, IAuditTarget, IAuditedSideEffects
{
    /// <summary>Public identifier of the account the event concerned; <c>null</c> when unknown.</summary>
    internal Guid? AccountId { get; init; }

    /// <summary>The account's status before the event, when it was applied.</summary>
    internal CustomerAccountStatuses? From { get; init; }

    /// <summary>The account's status after the event, when it was applied.</summary>
    internal CustomerAccountStatuses? To { get; init; }

    public Guid? AuditTargetId() => AccountId;

    public IEnumerable<string> AuditedSideEffects() =>
        From is { } from && To is { } to && from != to ? [CustomerAccountAuditActions.StatusChanged(from, to)] : [];
}
