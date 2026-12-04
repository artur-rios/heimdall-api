using System.ComponentModel.DataAnnotations;
using ArturRios.Data.Relational.Core.Entities;

namespace ArturRios.Heimdall.Domain.Entities;

/// <summary>
///     An address on Heimdall's waiting list (UC-70 to UC-73, FR-WL): someone who asked to be invited to become a
///     customer. Double opt-in — it is confirmed only by the holder of the mailed token, of which only the digest
///     is stored. <see cref="ConfirmationTokenHash" /> and <see cref="LastEmailSentAt" /> are written only by
///     conditional writes (FR-WL-03, NFR-27).
/// </summary>
public class WaitingListEntry : Entity<long>
{
    public Guid PublicId { get; init; } = Guid.NewGuid();

    [MaxLength(256)]
    public string Email { get; init; } = string.Empty;

    [MaxLength(64)]
    public string ConfirmationTokenHash { get; set; } = string.Empty;

    public DateTime CreatedAt { get; init; }

    public DateTime? ConfirmedAt { get; set; }

    public DateTime LastEmailSentAt { get; set; }

    /// <summary>When a customer invitation was last sent to the address (UC-64); <c>null</c> until then.</summary>
    public DateTime? InvitedAt { get; set; }

    [MaxLength(50)]
    public string PrivacyNoticeVersion { get; init; } = string.Empty;
}
