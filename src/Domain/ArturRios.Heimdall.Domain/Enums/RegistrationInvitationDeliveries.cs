using System.Text.Json.Serialization;

namespace ArturRios.Heimdall.Domain.Enums;

/// <summary>How an invitation's code reached the invitee (FR-RI-27).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RegistrationInvitationDeliveries>))]
public enum RegistrationInvitationDeliveries
{
    /// <summary>Heimdall mailed it.</summary>
    Email = 0,

    /// <summary>The application that sent the invitation received it, to send in its own email (FR-RI-28).</summary>
    Caller = 1
}
