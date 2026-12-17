using System.Net;
using ArturRios.Configuration.Enums;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Output;
using ArturRios.Util.Http;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for PUT /api/scopes/{id}/email-links. The rules are the handler's and the
// validator's and are unit-tested there; these pin the route, the role requirement and persistence.
[Collection(nameof(FunctionalCollection))]
public class ScopeControllerSetEmailLinksTests(PostgresFixture db) : WebApiTest<Program>(EnvironmentType.Local)
{
    private const string VerifyUrl = "https://fortuna.test/verify-email";
    private const string ResetUrl = "https://fortuna.test/password-reset";
    private const string InviteUrl = "https://fortuna.test/join";

    private static string Route(Guid scopeId) => $"/api/scopes/{scopeId}/email-links";

    private Task<HttpOutput<DataOutput<SetScopeEmailLinksCommandOutput?>?>> SetAsync(
        Guid scopeId, string? verificationUrl, string? passwordResetUrl) =>
        Gateway.PutAsync<DataOutput<SetScopeEmailLinksCommandOutput?>>(
            Route(scopeId), new { emailVerificationUrl = verificationUrl, passwordResetUrl });

    private async Task<Scope> PersistedAsync(Scope scope)
    {
        await using var context = db.CreateContext();
        return await context.Scopes.AsNoTracking().FirstAsync(x => x.PublicId == scope.PublicId);
    }

    [FunctionalFact]
    public async Task GivenSystemAdmin_WhenPutEmailLinks_ThenOkAndBothLinksAreStored()
    {
        var scope = await Seeds.ScopeAsync(db);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        var response = await SetAsync(scope.PublicId, VerifyUrl, ResetUrl);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(VerifyUrl, response.Body!.Data!.EmailVerificationUrl);
        Assert.Equal(ResetUrl, response.Body.Data.PasswordResetUrl);
        Assert.Contains(ScopeMessages.EmailLinksUpdatedSuccessfully, response.Body.Messages);

        var persisted = await PersistedAsync(scope);
        Assert.Equal(VerifyUrl, persisted.EmailVerificationUrl);
        Assert.Equal(ResetUrl, persisted.PasswordResetUrl);
    }

    [FunctionalFact]
    public async Task GivenSystemAdmin_WhenPutNullLinks_ThenTheStoredLinksAreCleared()
    {
        var scope = await Seeds.ScopeAsync(db);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));
        await SetAsync(scope.PublicId, VerifyUrl, ResetUrl);

        var response = await SetAsync(scope.PublicId, null, null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var persisted = await PersistedAsync(scope);
        Assert.Null(persisted.EmailVerificationUrl);
        Assert.Null(persisted.PasswordResetUrl);
    }

    [FunctionalFact]
    public async Task GivenARelativeLink_WhenPutEmailLinks_ThenBadRequestAndNothingIsStored()
    {
        var scope = await Seeds.ScopeAsync(db);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        var response = await SetAsync(scope.PublicId, "/verify-email", ResetUrl);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(ScopeMessages.EmailLinkInvalid, response.Body!.Errors);
        Assert.Null((await PersistedAsync(scope)).EmailVerificationUrl);
    }

    [FunctionalFact]
    public async Task GivenAUser_WhenPutEmailLinks_ThenForbiddenAndNothingIsStored()
    {
        var scope = await Seeds.ScopeAsync(db);
        Authorize(TestTokens.ForRole((int)Roles.User));

        var response = await SetAsync(scope.PublicId, VerifyUrl, ResetUrl);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var persisted = await PersistedAsync(scope);
        Assert.Null(persisted.EmailVerificationUrl);
        Assert.Null(persisted.PasswordResetUrl);
    }

    [FunctionalFact]
    public async Task GivenAnUnknownScope_WhenPutEmailLinks_ThenNotFound()
    {
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        var response = await SetAsync(Guid.NewGuid(), VerifyUrl, ResetUrl);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private Task<HttpOutput<DataOutput<SetScopeEmailLinksCommandOutput?>?>> PutBodyAsync(Guid scopeId, object body) =>
        Gateway.PutAsync<DataOutput<SetScopeEmailLinksCommandOutput?>>(Route(scopeId), body);

    [FunctionalFact]
    public async Task GivenNoInvitationUrl_WhenPutWithOne_ThenItIsStoredAndReturned()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await PutBodyAsync(scope.PublicId, new { registrationInvitationUrl = InviteUrl });

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(InviteUrl, response.Body!.Data!.RegistrationInvitationUrl);
        Assert.Equal(InviteUrl, (await PersistedAsync(scope)).RegistrationInvitationUrl);
    }

    [FunctionalFact]
    public async Task GivenAStoredInvitationUrl_WhenEmailLinksArePutWithoutIt_ThenItIsKept()
    {
        // Given a stored invitation link, and a body from a client that predates it (FR-SR-10)
        var scope = await Seeds.ScopeAsync(db);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));
        await PutBodyAsync(scope.PublicId, new { registrationInvitationUrl = InviteUrl });

        // When
        var response = await SetAsync(scope.PublicId, VerifyUrl, ResetUrl);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(InviteUrl, response.Body!.Data!.RegistrationInvitationUrl);
        var persisted = await PersistedAsync(scope);
        Assert.Equal(InviteUrl, persisted.RegistrationInvitationUrl);
        Assert.Equal(VerifyUrl, persisted.EmailVerificationUrl);
    }

    [FunctionalFact]
    public async Task GivenAStoredInvitationUrl_WhenPutWithNull_ThenCleared()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));
        await PutBodyAsync(scope.PublicId, new { registrationInvitationUrl = InviteUrl });

        // When the body carries the link as an explicit null
        var response = await PutBodyAsync(scope.PublicId, new { registrationInvitationUrl = (string?)null });

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(response.Body!.Data!.RegistrationInvitationUrl);
        Assert.Null((await PersistedAsync(scope)).RegistrationInvitationUrl);
    }

    [FunctionalFact]
    public async Task GivenANonHttpInvitationUrl_WhenPut_ThenBadRequest()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await PutBodyAsync(scope.PublicId, new { registrationInvitationUrl = "ftp://fortuna.test/join" });

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(ScopeMessages.EmailLinkInvalid, response.Body!.Errors);
        Assert.Null((await PersistedAsync(scope)).RegistrationInvitationUrl);
    }

    [FunctionalFact]
    public async Task GivenASystemAdmin_WhenSettingTheSender_ThenTheScopeAnswersIt()
    {
        // Given a deployment without Hermes, where any valid address is accepted (FR-SR-16)
        var scope = await Seeds.ScopeAsync(db);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await PutBodyAsync(scope.PublicId,
            new { senderAddress = "moneta@mg.example.com", senderName = "Moneta" });

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("moneta@mg.example.com", response.Body!.Data!.SenderAddress);
        Assert.Equal("Moneta", response.Body.Data.SenderName);
        var persisted = await PersistedAsync(scope);
        Assert.Equal("moneta@mg.example.com", persisted.EmailSenderAddress);
        Assert.Equal("Moneta", persisted.EmailSenderName);
    }

    [FunctionalFact]
    public async Task GivenASenderNameWithALineBreak_WhenPut_ThenBadRequestAndNothingIsStored()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await PutBodyAsync(scope.PublicId, new { senderName = "Moneta\nBcc: x@y.z" });

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null((await PersistedAsync(scope)).EmailSenderName);
    }

    [FunctionalFact]
    public async Task GivenAScopeOwner_WhenSettingTheSender_ThenForbiddenAndNothingIsStored()
    {
        // Given — TH-71: an owner, a customer among them, may not choose an address Heimdall's client may use
        var scope = await Seeds.ScopeAsync(db);
        var owner = await Seeds.PersonAsync(
            db, Roles.ScopeAdmin, new PersonOptions { Name = "Owner", EmailPrefix = "owner", Owns = [scope] });
        Authorize(TestTokens.For(owner.PublicId, (int)Roles.ScopeAdmin));

        // When
        var response = await PutBodyAsync(scope.PublicId,
            new { emailVerificationUrl = VerifyUrl, senderAddress = "moneta@mg.example.com", senderName = "Moneta" });

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(["Only a System Admin may change a scope's email sender."], response.Body!.Errors);
        var persisted = await PersistedAsync(scope);
        Assert.Null(persisted.EmailSenderAddress);
        Assert.Null(persisted.EmailVerificationUrl);
    }
}
