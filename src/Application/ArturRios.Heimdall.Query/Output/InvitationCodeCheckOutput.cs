using ArturRios.Mediator.Query;

namespace ArturRios.Heimdall.Query.Output;

/// <summary>UC-67's answer (FR-RI-18): whether the code would work, and until when. Nothing else about the invitation.</summary>
public class InvitationCodeCheckOutput : QueryOutput
{
    public bool Valid { get; init; }

    /// <summary>When the code stops working; only when <see cref="Valid" />.</summary>
    public DateTime? ExpiresAt { get; init; }
}
