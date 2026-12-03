using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.Domain.Tests;

// Unit tests for RegistrationInvitation (FR-RI-10, FR-RI-11, FR-RI-16) and RegistrationModes (FR-RI-02): the
// listed status is the first of Used, Exhausted, Expired, Revoked and Pending that applies; an invitation is
// open only while unused, unrevoked, unexpired and short of five wrong-address attempts; and each mode
// accepts invitations and opens self-registration exactly as the spec's table says.
public class RegistrationInvitationTests
{
    private static readonly DateTime s_now = new(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);

    private static RegistrationInvitation Invitation(DateTime expiresAt, DateTime? usedAt = null,
        DateTime? revokedAt = null, int failedAttempts = 0) => new()
        {
            ScopeId = 1,
            Email = "invitee@test.local",
            CodeHash = new string('a', 64),
            CreatedAt = s_now.AddDays(-1),
            ExpiresAt = expiresAt,
            UsedAt = usedAt,
            RevokedAt = revokedAt,
            FailedAttempts = failedAttempts
        };

    private static bool IsOpen(RegistrationInvitation invitation) =>
        RegistrationInvitation.OpenAt(s_now).Compile()(invitation);

    // Each row sets every condition below its expected status too, so a status that is checked out of order
    // answers the wrong one: an exhausted, expired, revoked row that was used is still Used, and so on.
    public static TheoryData<string, RegistrationInvitationStatuses> EndStates => new()
    {
        { "used, exhausted, expired and revoked", RegistrationInvitationStatuses.Used },
        { "exhausted, expired and revoked", RegistrationInvitationStatuses.Exhausted },
        { "expired and revoked after expiry", RegistrationInvitationStatuses.Expired },
        { "revoked before expiry", RegistrationInvitationStatuses.Revoked },
        { "open", RegistrationInvitationStatuses.Pending }
    };

    private static RegistrationInvitation InState(string state) => state switch
    {
        // UsedAt and RevokedAt are never both set in the database (ck_registration_invitation_one_end), but
        // the precedence must not depend on that.
        "used, exhausted, expired and revoked" => Invitation(s_now.AddHours(-2), usedAt: s_now.AddHours(-3),
            revokedAt: s_now.AddHours(-1), failedAttempts: RegistrationInvitation.MaxFailedAttempts),
        "exhausted, expired and revoked" => Invitation(s_now.AddHours(-2), revokedAt: s_now.AddHours(-1),
            failedAttempts: RegistrationInvitation.MaxFailedAttempts),
        "expired and revoked after expiry" => Invitation(s_now.AddHours(-2), revokedAt: s_now.AddHours(-1)),
        "revoked before expiry" => Invitation(s_now.AddHours(1), revokedAt: s_now.AddHours(-1)),
        "open" => Invitation(s_now.AddHours(1)),
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null)
    };

    [UnitTheory]
    [MemberData(nameof(EndStates))]
    public void GivenEachEndState_WhenStatusIsRead_ThenPrecedenceIsUsedExhaustedExpiredRevokedPending(
        string state, RegistrationInvitationStatuses expected)
    {
        // Given
        var invitation = InState(state);

        // When
        var status = invitation.StatusAt(s_now);

        // Then
        Assert.Equal(expected, status);
    }

    [UnitFact]
    public void GivenARevocationAfterExpiry_WhenStatusIsRead_ThenExpired()
    {
        // Given — it ran out, and was revoked later, when a new invitation to the address closed it (FR-RI-08)
        var invitation = Invitation(s_now.AddDays(-2), revokedAt: s_now.AddDays(-1));

        // When
        var status = invitation.StatusAt(s_now);

        // Then
        Assert.Equal(RegistrationInvitationStatuses.Expired, status);
    }

    [UnitFact]
    public void GivenARevocationAtTheExpiryInstant_WhenStatusIsRead_ThenExpired()
    {
        // Given — the instant of expiry already counts as expired, as OpenAt says
        var invitation = Invitation(s_now.AddDays(-1), revokedAt: s_now.AddDays(-1));

        // When
        var status = invitation.StatusAt(s_now);

        // Then
        Assert.Equal(RegistrationInvitationStatuses.Expired, status);
    }

    [UnitFact]
    public void GivenAnUnrevokedInvitationPastItsExpiry_WhenStatusIsRead_ThenExpired()
    {
        // Given
        var invitation = Invitation(s_now);

        // When
        var status = invitation.StatusAt(s_now);

        // Then
        Assert.Equal(RegistrationInvitationStatuses.Expired, status);
    }

    [UnitFact]
    public void GivenFiveFailedAttempts_WhenOpenAtIsEvaluated_ThenFalse()
    {
        // Given
        var invitation = Invitation(s_now.AddHours(1), failedAttempts: 5);

        // When
        var open = IsOpen(invitation);

        // Then
        Assert.False(open);
    }

    [UnitFact]
    public void GivenFourFailedAttempts_WhenOpenAtIsEvaluated_ThenTrue()
    {
        // Given
        var invitation = Invitation(s_now.AddHours(1), failedAttempts: 4);

        // When
        var open = IsOpen(invitation);

        // Then
        Assert.True(open);
    }

    [UnitTheory]
    [InlineData("used")]
    [InlineData("revoked")]
    [InlineData("expiring now")]
    public void GivenAnEndedInvitation_WhenOpenAtIsEvaluated_ThenFalse(string state)
    {
        // Given
        var invitation = state switch
        {
            "used" => Invitation(s_now.AddHours(1), usedAt: s_now.AddMinutes(-1)),
            "revoked" => Invitation(s_now.AddHours(1), revokedAt: s_now.AddMinutes(-1)),
            _ => Invitation(s_now)
        };

        // When
        var open = IsOpen(invitation);

        // Then
        Assert.False(open);
    }

    [UnitTheory]
    [InlineData(RegistrationModes.Closed, false, false)]
    [InlineData(RegistrationModes.OpenWithoutInvites, false, true)]
    [InlineData(RegistrationModes.InviteOnly, true, false)]
    [InlineData(RegistrationModes.OpenWithInvites, true, true)]
    public void GivenEachMode_WhenAcceptsInvitationsAndOpensSelfRegistrationAreRead_ThenTheyMatchTheSpecTable(
        RegistrationModes mode, bool acceptsInvitations, bool opensSelfRegistration)
    {
        // Given / When
        var accepts = mode.AcceptsInvitations();
        var opens = mode.OpensSelfRegistration();

        // Then
        Assert.Equal(acceptsInvitations, accepts);
        Assert.Equal(opensSelfRegistration, opens);
    }

    [UnitTheory]
    [InlineData(RegistrationModes.Closed, false)]
    [InlineData(RegistrationModes.OpenWithoutInvites, true)]
    [InlineData(RegistrationModes.InviteOnly, false)]
    [InlineData(RegistrationModes.OpenWithInvites, true)]
    public void GivenEachMode_WhenOpenToSelfRegistrationIsEvaluated_ThenItAgreesWithTheExtension(
        RegistrationModes mode, bool expected)
    {
        // Given
        var scope = new Scope { RegistrationMode = mode };

        // When
        var open = Scope.OpenToSelfRegistration.Compile()(scope);

        // Then
        Assert.Equal(expected, open);
        Assert.Equal(mode.OpensSelfRegistration(), open);
    }

    [UnitFact]
    public void GivenTheModes_WhenTheirValuesAreRead_ThenTheyAreTheStoredNumbers()
    {
        // Given / When / Then — the migration, the check constraints and the spec name these numbers
        Assert.Equal(0, (int)RegistrationModes.Closed);
        Assert.Equal(1, (int)RegistrationModes.OpenWithoutInvites);
        Assert.Equal(2, (int)RegistrationModes.InviteOnly);
        Assert.Equal(3, (int)RegistrationModes.OpenWithInvites);
    }
}
