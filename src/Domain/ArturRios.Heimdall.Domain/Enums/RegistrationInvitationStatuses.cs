using System.ComponentModel;
using System.Text.Json.Serialization;

namespace ArturRios.Heimdall.Domain.Enums;

/// <summary>
///     The status a registration invitation is listed with (FR-RI-16). Computed from the row, never stored,
///     by <c>RegistrationInvitation.StatusAt</c>, which answers the first that applies of <see cref="Used" />,
///     <see cref="Exhausted" />, <see cref="Expired" />, <see cref="Revoked" /> and <see cref="Pending" />.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<RegistrationInvitationStatuses>))]
public enum RegistrationInvitationStatuses
{
    /// <summary>Still open: unused, unrevoked, unexpired and short of five wrong-address attempts.</summary>
    [Description("Open, waiting to be used")]
    Pending = 0,

    /// <summary>Its code registered an identity.</summary>
    [Description("Used to register")]
    Used = 1,

    /// <summary>Revoked by an owner or a System Admin, or closed by a newer invitation, before it expired.</summary>
    [Description("Revoked before it expired")]
    Revoked = 2,

    /// <summary>Its expiry came before any revocation, or has passed and it was never revoked.</summary>
    [Description("Expired")]
    Expired = 3,

    /// <summary>Five wrong-address attempts were charged to it (FR-RI-11).</summary>
    [Description("Exhausted by wrong-address attempts")]
    Exhausted = 4
}
