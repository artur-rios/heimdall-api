using System.ComponentModel;
using System.Text.Json.Serialization;

namespace ArturRios.Heimdall.Domain.Enums;

/// <summary>
///     What a registration invitation send did for one address (FR-RI-13). Only <see cref="Sent" /> stores an
///     invitation and mails a code; the others change nothing.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<InvitationSendOutcomes>))]
public enum InvitationSendOutcomes
{
    /// <summary>A new invitation was stored and its code emailed; the address's earlier code was revoked.</summary>
    [Description("Invited; the code was emailed")]
    Sent = 0,

    /// <summary>The address already belongs to an identity of the target.</summary>
    [Description("Already registered in the target")]
    AlreadyRegistered = 1,

    /// <summary>The target already sent the address an invitation within the cooldown.</summary>
    [Description("Invited too recently; the earlier code still works")]
    CoolingDown = 2,

    /// <summary>The address fails the person-email rules.</summary>
    [Description("Not a valid email address")]
    Invalid = 3
}
