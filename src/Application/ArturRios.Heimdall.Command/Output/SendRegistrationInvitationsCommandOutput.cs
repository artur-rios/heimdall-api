using System.Text.Json.Serialization;
using ArturRios.Heimdall.Command.Auditing;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Output;

/// <summary>
///     What a send did for one address (FR-RI-13). The code is in it only for a caller-delivered
///     <see cref="InvitationSendOutcomes.Sent" /> (FR-RI-28); an emailed code never is.
/// </summary>
/// <param name="Email">The address, trimmed, as given.</param>
/// <param name="Outcome">What happened to it.</param>
/// <param name="InvitationId">The new invitation's public id, when <see cref="InvitationSendOutcomes.Sent" />.</param>
/// <param name="ExpiresAt">When the new invitation's code stops working, when <see cref="InvitationSendOutcomes.Sent" />.</param>
public sealed record InvitationSendResult(
    string Email,
    InvitationSendOutcomes Outcome,
    Guid? InvitationId,
    DateTime? ExpiresAt,
    // FR-RI-28: only a caller-delivered Sent result carries its code; on every other the member is left out.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Code = null);

/// <summary>
///     Result of <see cref="Input.SendRegistrationInvitationsCommand" /> (UC-64): one result per distinct address,
///     in the order given.
/// </summary>
public class SendRegistrationInvitationsCommandOutput : CommandOutput, IAuditedSideEffects
{
    public List<InvitationSendResult> Results { get; init; } = [];

    /// <summary>
    ///     Each invitation sent is audited as its own entry (FR-RI-15), under
    ///     <see cref="RegistrationInvitationAuditActions.Sent" />, or
    ///     <see cref="RegistrationInvitationAuditActions.SentToCaller" /> when its code went to the caller (FR-RI-28).
    /// </summary>
    public IEnumerable<string> AuditedSideEffects() => SentInvitations().Select(sent => sent.Action);

    /// <summary>
    ///     The send has no single target, so each entry targets its invitation's public id — never the address,
    ///     which the trail must not hold (NFR-22).
    /// </summary>
    public IEnumerable<AuditedSideEffect> AuditedSideEffectEntries(Guid? commandTargetId) =>
        SentInvitations().Select(sent => new AuditedSideEffect(sent.Action, sent.Id));

    // Only a caller-delivered Sent result carries its code (FR-RI-28), so the code tells the delivery; it is
    // never itself written.
    private IEnumerable<(string Action, Guid Id)> SentInvitations() =>
        Results
            .Where(result => result is { Outcome: InvitationSendOutcomes.Sent, InvitationId: not null })
            .Select(result => (result.Code is null
                ? RegistrationInvitationAuditActions.Sent
                : RegistrationInvitationAuditActions.SentToCaller, result.InvitationId!.Value));
}
