namespace ArturRios.Heimdall.Command.Auditing;

/// <summary>One further audit entry a command's output reports: the action, and the entry's target.</summary>
public sealed record AuditedSideEffect(string Action, Guid? TargetId);

/// <summary>
///     An output whose command, besides its own write, carried out an action that has a use case of
///     its own — and that a reader of the audit trail would look for under that action's name.
///     <see cref="AuditingCommandHandler{TCommand,TOutput}" /> records one further entry for each,
///     after the command's own entry (NFR-09) — on the same target unless the output names another.
/// </summary>
/// <remarks>
///     <para>
///         The trail otherwise holds one entry per command, naming the command. That is enough when
///         everything a command does is implied by its name, and misleading when it is not: an
///         erasure request that also lifts the subject's restriction (UC-42) would leave the
///         restriction's end recorded nowhere a reader looking for restriction lifts (UC-45) would
///         find it.
///     </para>
///     <para>
///         Methods rather than properties, so they never reach the serialized response or the
///         OpenAPI document.
///     </para>
/// </remarks>
public interface IAuditedSideEffects
{
    /// <summary>
    ///     The action name to record for each side effect that took place — the name of the command
    ///     that performs the same action on its own, e.g. <c>"LiftProcessingRestrictionCommand"</c>.
    ///     Empty when there were none.
    /// </summary>
    IEnumerable<string> AuditedSideEffects();

    /// <summary>
    ///     The entries to write for <see cref="AuditedSideEffects" />: by default each on the command's own
    ///     target, <paramref name="commandTargetId" />. An output whose side effects each have a target of their
    ///     own — the invitations of one send (FR-RI-15) — answers with those instead.
    /// </summary>
    IEnumerable<AuditedSideEffect> AuditedSideEffectEntries(Guid? commandTargetId) =>
        AuditedSideEffects().Select(action => new AuditedSideEffect(action, commandTargetId));
}
