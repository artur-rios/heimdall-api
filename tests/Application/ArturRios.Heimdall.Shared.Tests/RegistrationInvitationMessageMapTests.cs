using System.Reflection;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Util.Http;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.Shared.Tests;

// Unit tests for the registration modes' and invitations' statuses (UC-62…UC-69): every message
// RegistrationInvitationMessages declares resolves to a status, so none ships answering the resolver's
// 400 default by accident, and the scope's mode messages carry the statuses UC-62 and UC-24 name.
public class RegistrationInvitationMessageMapTests
{
    [UnitFact]
    public void GivenEveryMessage_WhenTheMapIsRead_ThenEachHasAStatus()
    {
        // Given every canonical message RegistrationInvitationMessages declares
        var messages = typeof(RegistrationInvitationMessages)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral)
            .Select(field => (string)field.GetRawConstantValue()!)
            .ToList();

        // When
        var unmapped = messages
            .Where(message => !RegistrationInvitationMessageMap.StatusCodes.ContainsKey(message))
            .ToList();

        // Then
        Assert.NotEmpty(messages);
        Assert.Empty(unmapped);
    }

    [UnitFact]
    public void GivenHeimdallsModeMessages_WhenResolved_ThenTheyCarryUc63sStatuses()
    {
        // Given
        var map = RegistrationInvitationMessageMap.StatusCodes;

        // When
        // UC-63 main flow 200; AF-63a and AF-63b 400
        var statuses = new[]
        {
            map[RegistrationInvitationMessages.HeimdallRegistrationModeUpdated],
            map[ScopeMessages.RegistrationModeRequired],
            map[RegistrationInvitationMessages.HeimdallModeNotAllowed]
        };

        // Then
        Assert.Equal([HttpStatusCodes.Ok, HttpStatusCodes.BadRequest, HttpStatusCodes.BadRequest], statuses);
    }

    [UnitFact]
    public void GivenTheInvitationMessages_WhenResolved_ThenTheyCarryTheStatusesTheSpecNames()
    {
        // Given
        var map = RegistrationInvitationMessageMap.StatusCodes;

        // When
        var statuses = new[]
        {
            map[RegistrationInvitationMessages.EmailsRequired],
            map[RegistrationInvitationMessages.TooManyEmails],
            map[RegistrationInvitationMessages.LifetimeOutOfRange],
            map[RegistrationInvitationMessages.InvitationsNotAccepted],
            map[RegistrationInvitationMessages.InvitationsProcessed],
            map[RegistrationInvitationMessages.InvitationNotFound],
            map[RegistrationInvitationMessages.InvitationAlreadyUsed],
            map[RegistrationInvitationMessages.InvitationAlreadyRevoked],
            map[RegistrationInvitationMessages.InvitationAlreadyExpired],
            map[RegistrationInvitationMessages.InvitationRevoked]
        };

        // Then
        Assert.Equal(
            [
                HttpStatusCodes.BadRequest, HttpStatusCodes.BadRequest, HttpStatusCodes.BadRequest,
                HttpStatusCodes.Conflict, HttpStatusCodes.Ok, HttpStatusCodes.NotFound, HttpStatusCodes.Conflict,
                HttpStatusCodes.Conflict, HttpStatusCodes.Conflict, HttpStatusCodes.Ok
            ],
            statuses);
    }

    [UnitFact]
    public void GivenTheScopesModeMessages_WhenResolved_ThenTheyCarryUc62AndUc24sStatuses()
    {
        // Given
        var map = ScopeMessageMap.StatusCodes;

        // When
        // UC-62 main flow 200; AF-62a 400; AF-62d and UC-24's refusal on a Closed scope 409
        var statuses = new[]
        {
            map[ScopeMessages.RegistrationModeUpdatedSuccessfully],
            map[ScopeMessages.RegistrationModeRequired],
            map[ScopeMessages.CloseRequiresGoogleSignInOff],
            map[ScopeMessages.GoogleSignInRequiresOpenRegistration]
        };

        // Then
        Assert.Equal(
            [HttpStatusCodes.Ok, HttpStatusCodes.BadRequest, HttpStatusCodes.Conflict, HttpStatusCodes.Conflict],
            statuses);
    }

    [UnitFact]
    public void GivenTheNewMessages_WhenRead_ThenTheyAreTheSpecifiedStrings()
    {
        // Given
        // the texts of the Use Case Specification (UC-24, UC-62, UC-63)

        // When
        string[] texts =
        [
            ScopeMessages.RegistrationModeRequired, ScopeMessages.RegistrationModeUpdatedSuccessfully,
            ScopeMessages.CloseRequiresGoogleSignInOff, ScopeMessages.GoogleSignInRequiresOpenRegistration,
            RegistrationInvitationMessages.HeimdallModeNotAllowed,
            RegistrationInvitationMessages.HeimdallRegistrationModeUpdated
        ];

        // Then
        Assert.Equal(
            [
                "Registration mode is required.", "Registration mode updated successfully.",
                "Turn off Google sign-in before closing registration.",
                "Open the scope's registration before enabling Google sign-in.",
                "Heimdall's registration can only be Closed or InviteOnly.",
                "Heimdall's registration mode updated successfully."
            ],
            texts);
    }

    [UnitFact]
    public void GivenAnApplicationsRefusals_WhenResolved_ThenTheyAre401And403()
    {
        // Given (FR-AP-18)
        var map = RegistrationInvitationMessageMap.StatusCodes;

        // When / Then: a token no longer honoured, and one honoured but not here
        Assert.Equal(HttpStatusCodes.Unauthorized, map[ApplicationTokenMessages.TokenNotAccepted]);
        Assert.Equal(HttpStatusCodes.Forbidden, map[RegistrationInvitationMessages.ApplicationMayNotInvite]);
        Assert.Equal(
            "This application may not manage this scope's registration invitations.",
            RegistrationInvitationMessages.ApplicationMayNotInvite);
    }
}
