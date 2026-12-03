using System.ComponentModel;
using System.Text.Json.Serialization;

namespace ArturRios.Heimdall.Domain.Enums;

/// <summary>
///     How a target — a scope, or Heimdall itself — admits registrations (FR-RI-01). Stored as its number,
///     which the check constraints and the migration name; read and written by the API as its name.
/// </summary>
/// <remarks>
///     Heimdall itself takes only <see cref="Closed" /> and <see cref="InviteOnly" /> (FR-RI-06): an open
///     mode there would let anyone become a System Admin.
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter<RegistrationModes>))]
public enum RegistrationModes
{
    /// <summary>Nobody registers; only owners and System Admins create Users (UC-06). Google sign-in can't be on.</summary>
    [Description("No registration; owners and System Admins create accounts")]
    Closed = 0,

    /// <summary>Anyone registers through UC-47; invitations are neither sent nor accepted.</summary>
    [Description("Anyone may register; invitations are not accepted")]
    OpenWithoutInvites = 1,

    /// <summary>Only the holder of an invitation code registers (UC-68).</summary>
    [Description("Registration only with an invitation code")]
    InviteOnly = 2,

    /// <summary>Anyone registers through UC-47, and an invitation code registers at once (UC-68).</summary>
    [Description("Anyone may register, and invitation codes are accepted")]
    OpenWithInvites = 3
}

/// <summary>The two questions FR-RI-02 asks of a mode, answered in one place.</summary>
public static class RegistrationModesExtensions
{
    /// <summary>Whether invitations may be sent to, and redeemed in, a target in this mode.</summary>
    public static bool AcceptsInvitations(this RegistrationModes mode) =>
        mode is RegistrationModes.InviteOnly or RegistrationModes.OpenWithInvites;

    /// <summary>Whether anyone may register without a code through UC-47 (the scope's <c>selfRegistrationEnabled</c>).</summary>
    public static bool OpensSelfRegistration(this RegistrationModes mode) =>
        mode is RegistrationModes.OpenWithInvites or RegistrationModes.OpenWithoutInvites;
}
