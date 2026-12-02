using System.Text.Json.Serialization;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>
///     Intent to invite addresses to register (UC-64, FR-RI-12): in a scope, as <c>User</c>s, or in Heimdall, as
///     <c>SystemAdmin</c>s. The target comes from the route and the actor from the token; the body carries the
///     addresses and, optionally, how long the codes stay valid.
/// </summary>
public class SendRegistrationInvitationsCommand : BaseCommand, IActorScoped
{
    /// <summary>The fewest seconds an invitation may be valid for: one hour.</summary>
    public const int MinLifetimeInSeconds = 3600;

    /// <summary>The most seconds an invitation may be valid for: 30 days.</summary>
    public const int MaxLifetimeInSeconds = 2592000;

    /// <summary>How long an invitation is valid for when the request does not say: seven days.</summary>
    public const int DefaultLifetimeInSeconds = 604800;

    /// <summary>The most distinct addresses one request may invite.</summary>
    public const int MaxEmails = 50;

    /// <summary>The target scope's public id, from the route; <c>null</c> for Heimdall.</summary>
    [JsonIgnore]
    public Guid? ScopeId { get; set; }

    /// <summary>The addresses to invite, 1 to 50 once trimmed and with case-insensitive duplicates collapsed.</summary>
    public List<string> Emails { get; init; } = [];

    /// <summary>How long the codes stay valid, 3600 to 2592000 seconds; 604800 (seven days) when omitted.</summary>
    public int? LifetimeInSeconds { get; init; }

    [JsonIgnore]
    public Guid ActingPersonId { get; set; }

    [JsonIgnore]
    public int ActingRole { get; set; }

    /// <summary>
    ///     The addresses to process, in the order given: each trimmed, blanks dropped, and every later one equal to an
    ///     earlier one but for case dropped (FR-RI-12). A method, so it never reaches the OpenAPI document.
    /// </summary>
    public IReadOnlyList<string> DistinctEmails() =>
    [
        .. (Emails ?? [])
            .Where(email => !string.IsNullOrWhiteSpace(email))
            .Select(email => email.Trim())
            .DistinctBy(email => email.ToLowerInvariant())
    ];
}
