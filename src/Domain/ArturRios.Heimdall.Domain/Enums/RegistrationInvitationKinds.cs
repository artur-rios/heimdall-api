using System.Text.Json.Serialization;

namespace ArturRios.Heimdall.Domain.Enums;

/// <summary>
///     What an invitation's code registers (FR-RI-25). Every invitation has one: a scope's is always
///     <see cref="ScopeUser" />, and a Heimdall invitation is <see cref="SystemAdmin" /> or <see cref="Customer" />,
///     named by its sender. A code redeems only where its kind is expected.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<RegistrationInvitationKinds>))]
public enum RegistrationInvitationKinds
{
    /// <summary>Registers a <c>SystemAdmin</c> (UC-69).</summary>
    SystemAdmin = 0,

    /// <summary>Registers a <c>ScopeAdmin</c> holding a customer account (UC-74).</summary>
    Customer = 1,

    /// <summary>Registers a <c>User</c> of the invitation's scope (UC-68, UC-25).</summary>
    ScopeUser = 2
}
