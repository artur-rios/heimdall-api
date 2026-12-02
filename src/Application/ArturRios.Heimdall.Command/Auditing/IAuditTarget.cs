namespace ArturRios.Heimdall.Command.Auditing;

/// <summary>
///     An output that names the entity its command affected under a property other than a <see cref="Guid" />
///     <c>Id</c> or <c>PublicId</c>, which <see cref="AuditingCommandHandler{TCommand,TOutput}" /> would otherwise
///     look for, so the command's audit entry still records it (NFR-09: "the affected entity where one was
///     resolved").
/// </summary>
/// <remarks>
///     <para>
///         The registrations need it (UC-68, UC-69): their response names the created identity <c>personId</c>, as
///         the specification says, and UC-47's answer through the same output has none, so the property is a
///         nullable <c>PersonId</c>. Their caller is anonymous, so the target is the only thing that ties the entry
///         to the account.
///     </para>
///     <para>
///         A method rather than a property, as <see cref="IAuditedSideEffects" />' are, so it never reaches the
///         serialized response or the OpenAPI document.
///     </para>
/// </remarks>
public interface IAuditTarget
{
    /// <summary>The public identifier of the entity the command affected; <c>null</c> when it affected none.</summary>
    Guid? AuditTargetId();
}
