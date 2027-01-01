using ArturRios.Mediator.Command;

namespace ArturRios.Heimdall.Command.Output;

/// <summary>
///     Result of <see cref="Input.PurgeExpiredTokensCommand" />: how many rows the run removed from
///     each table. Zero everywhere is an ordinary successful run, not a failure — most runs find
///     nothing to do.
/// </summary>
/// <remarks>
///     Deliberately carries no <c>Id</c>: a purge has no single target entity, so the auditing
///     decorator records the entry with a null <c>TargetId</c>, which is the honest answer. The
///     counts are what make the entry useful.
/// </remarks>
public class PurgeExpiredTokensCommandOutput : CommandOutput
{
    /// <summary>Password reset tokens removed (UC-12/UC-13).</summary>
    public int PasswordResetTokensPurged { get; init; }

    /// <summary>Email verification tokens removed (UC-14/UC-15).</summary>
    public int EmailVerificationTokensPurged { get; init; }

    /// <summary>Two-factor email codes removed (UC-36/UC-38).</summary>
    public int TwoFactorEmailCodesPurged { get; init; }

    /// <summary>Unconfirmed pending registrations removed (UC-47).</summary>
    public int PendingRegistrationsPurged { get; init; }

    /// <summary>Revoked or expired application credentials removed (UC-55).</summary>
    public int ApplicationCredentialsPurged { get; init; }

    /// <summary>Registration-attempt notice budgets whose window had ended removed (FR-SR-14).</summary>
    public int AttemptNoticeBudgetsPurged { get; init; }

    /// <summary>Records of used Google ID tokens removed (FR-GO-21).</summary>
    public int GoogleIdTokenUsesPurged { get; init; }

    /// <summary>Scope owner invitations that ended or expired more than 90 days ago, removed (FR-SC-18).</summary>
    public int ScopeOwnerInvitationsPurged { get; init; }

    /// <summary>Registration invitations that ended or expired more than 30 days ago, removed (FR-RI-24).</summary>
    public int RegistrationInvitationsPurged { get; init; }

    /// <summary>Waiting-list entries past their retention, unconfirmed or confirmed, removed (FR-WL-08).</summary>
    public int WaitingListEntriesPurged { get; init; }

    /// <summary>Billing events received more than 365 days ago, removed (FR-BI-17).</summary>
    public int BillingEventsPurged { get; init; }

    /// <summary>
    ///     Rows across all eleven tables still due once the run ended (#206): left because a table reached
    ///     <c>MaxBatchesPerTick</c> full batches, or because another transaction held them when their batch
    ///     was deleted (#392). Zero when every table drained.
    /// </summary>
    /// <remarks>
    ///     Counted only for a table whose run stopped at the cap or passed rows by, since a batch that was not
    ///     full and removed all it selected took everything that was due: a run that keeps up costs no count
    ///     at all, and a backlog that is not draining shows here run after run. A row passed by because
    ///     another write was removing it may be gone by the time it is counted.
    /// </remarks>
    public int Backlog { get; init; }

    /// <summary>Rows removed across all eleven tables.</summary>
    public int TotalPurged =>
        PasswordResetTokensPurged + EmailVerificationTokensPurged + TwoFactorEmailCodesPurged +
        PendingRegistrationsPurged + ApplicationCredentialsPurged + AttemptNoticeBudgetsPurged +
        GoogleIdTokenUsesPurged + ScopeOwnerInvitationsPurged + RegistrationInvitationsPurged +
        WaitingListEntriesPurged + BillingEventsPurged;
}
