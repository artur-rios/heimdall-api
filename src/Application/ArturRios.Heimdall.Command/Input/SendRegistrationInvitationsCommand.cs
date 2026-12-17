using System.Text.Json.Serialization;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Input;

/// <summary>
///     Intent to invite addresses to register (UC-64, FR-RI-12): in a scope, as <c>User</c>s, or in Heimdall, as
///     <c>SystemAdmin</c>s or customers (FR-RI-25). The target comes from the route and the actor from the token; the
///     body carries the addresses, for Heimdall the kind, for a customer an optional free plan, and optionally how
///     long the codes stay valid.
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

    /// <summary>
    ///     For Heimdall, what the codes register: <c>systemAdmin</c> or <c>customer</c>, in any case; required there and
    ///     refused for a scope, whose invitations always register its Users (FR-RI-25).
    /// </summary>
    public string? Kind { get; set; }

    /// <summary>A customer invitation's free plan: <c>starter</c>, <c>growth</c> or <c>scale</c>.</summary>
    public string? ComplimentaryPlan { get; init; }

    /// <summary>When that free plan ends, in the future; none for a plan without an end.</summary>
    public DateTime? ComplimentaryUntil { get; init; }

    /// <summary>The addresses to invite, 1 to 50 once trimmed and with case-insensitive duplicates collapsed.</summary>
    public List<string> Emails { get; init; } = [];

    /// <summary>How long the codes stay valid, 3600 to 2592000 seconds; 604800 (seven days) when omitted.</summary>
    public int? LifetimeInSeconds { get; init; }

    /// <summary>
    ///     How the codes reach the invitees (FR-RI-27): <c>email</c> (the default) or <c>caller</c>, which only an
    ///     application acting with its own token may ask for, case-insensitively.
    /// </summary>
    public string? Delivery { get; init; }

    [JsonIgnore]
    public Guid ActingPersonId { get; set; }

    [JsonIgnore]
    public int ActingRole { get; set; }

    /// <summary>
    ///     The application acting with its own token (FR-AP-18), set by the controller's application action and
    ///     cleared by its person action, so it never comes from the request; <c>null</c> when a person acts.
    /// </summary>
    [JsonIgnore]
    public ApplicationTokenPrincipal? ActingApplication { get; set; }

    /// <summary>
    ///     The kind the codes will have: <c>ScopeUser</c> for a scope, else the one <see cref="Kind" /> names, or
    ///     <c>null</c> when it names neither Heimdall kind. A method, so it never reaches the OpenAPI document.
    /// </summary>
    public RegistrationInvitationKinds? TargetKind()
    {
        if (ScopeId is not null)
        {
            return RegistrationInvitationKinds.ScopeUser;
        }

        return Kind?.Trim().ToLowerInvariant() switch
        {
            "systemadmin" => RegistrationInvitationKinds.SystemAdmin,
            "customer" => RegistrationInvitationKinds.Customer,
            _ => null
        };
    }

    /// <summary>The delivery <see cref="Delivery" /> names: <c>Email</c> when it is absent, <c>null</c> when unknown.</summary>
    public RegistrationInvitationDeliveries? TargetDelivery() =>
        string.IsNullOrWhiteSpace(Delivery)
            ? RegistrationInvitationDeliveries.Email
            : Delivery.Trim().ToLowerInvariant() switch
            {
                "email" => RegistrationInvitationDeliveries.Email,
                "caller" => RegistrationInvitationDeliveries.Caller,
                _ => null
            };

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
