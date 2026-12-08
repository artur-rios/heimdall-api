namespace ArturRios.Heimdall.Domain.Enums;

/// <summary>The emails sent to a customer about their account (stage 2c), stored as the number.</summary>
public enum CustomerNoticeKinds
{
    /// <summary>The grace period started.</summary>
    GraceStarted = 0,

    /// <summary>Seven days of grace are left.</summary>
    GraceSevenDaysLeft = 1,

    /// <summary>Two days of grace are left.</summary>
    GraceTwoDaysLeft = 2,

    /// <summary>The account was suspended.</summary>
    Suspended = 3,

    /// <summary>Thirty days are left before the scopes are deleted.</summary>
    DeletionThirtyDaysLeft = 4,

    /// <summary>Seven days are left before the scopes are deleted.</summary>
    DeletionSevenDaysLeft = 5,

    /// <summary>The scopes were deleted.</summary>
    ScopesDeleted = 6,

    /// <summary>The plan's user limit is reached.</summary>
    PlanFull = 7
}
