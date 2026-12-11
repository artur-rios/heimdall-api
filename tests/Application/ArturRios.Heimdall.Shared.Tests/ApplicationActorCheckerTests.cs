using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using Application = ArturRios.Heimdall.Domain.Entities.Application;

namespace ArturRios.Heimdall.Shared.Tests;

// Unit tests for ApplicationActorChecker (UC-57, FR-AP-18): an application token is honoured only while its
// credential, application and scope are live and agree with it and the scope's account is not suspended; and an
// application may manage registration invitations only of its own scope, and only with the permission (UC-83).
public class ApplicationActorCheckerTests
{
    private readonly AsyncFakeRepository<ApplicationCredential, long> _credentials = new();

    private ApplicationActorChecker Checker() => new(_credentials);

    private async Task<ApplicationCredential> SeedAsync(
        bool mayInvite = true, bool applicationDeleted = false, bool scopeDeleted = false, DateTime? expiresAt = null,
        DateTime? revokedAt = null, CustomerAccountStatuses? accountStatus = null)
    {
        var scope = new Scope
        {
            Id = 7,
            PublicId = Guid.NewGuid(),
            Name = "Moneta",
            IsDeleted = scopeDeleted,
            CustomerAccount = accountStatus is { } status
                ? new CustomerAccount { Id = 1, PersonId = 999, Status = status }
                : null
        };
        var application = new Application
        {
            Id = 3,
            PublicId = Guid.NewGuid(),
            Name = "Moneta API",
            IsDeleted = applicationDeleted,
            CanSendRegistrationInvitations = mayInvite,
            ScopeId = scope.Id,
            Scope = scope
        };
        var credential = new ApplicationCredential
        {
            Id = 1,
            ApplicationId = application.Id,
            Application = application,
            SecretHash = "h",
            ExpiresAt = expiresAt,
            RevokedAt = revokedAt
        };
        await _credentials.CreateAsync(credential);
        return credential;
    }

    private static ApplicationTokenPrincipal TokenOf(ApplicationCredential credential, Guid? scopeId = null) =>
        new(credential.Application.PublicId, scopeId ?? credential.Application.Scope.PublicId, credential.PublicId,
            DateTime.UtcNow.AddMinutes(10));

    [UnitFact]
    public async Task GivenALiveApplicationWithThePermission_WhenCheckedForItsScope_ThenAllowed()
    {
        // Given
        var credential = await SeedAsync();

        // When
        var check = await Checker().CheckInvitationsAsync(TokenOf(credential), credential.Application.Scope.PublicId);

        // Then
        Assert.Equal(ApplicationActorAccess.Allowed, check.Access);
        Assert.NotNull(check.Application);
        Assert.Equal(3, check.Application.Id);
        Assert.Equal(credential.Application.PublicId, check.Application.PublicId);
        Assert.Equal("Moneta API", check.Application.Name);
        Assert.Equal(7, check.Application.ScopeId);
    }

    [UnitFact]
    public async Task GivenThePermissionOff_WhenChecked_ThenForbidden()
    {
        // Given
        var credential = await SeedAsync(mayInvite: false);

        // When
        var check = await Checker().CheckInvitationsAsync(TokenOf(credential), credential.Application.Scope.PublicId);

        // Then
        Assert.Equal(ApplicationActorAccess.Forbidden, check.Access);
    }

    [UnitFact]
    public async Task GivenAnotherScopesId_WhenChecked_ThenForbidden()
    {
        // Given an application allowed to invite to its own scope
        var credential = await SeedAsync();

        // When it aims at another scope
        var check = await Checker().CheckInvitationsAsync(TokenOf(credential), Guid.NewGuid());

        // Then
        Assert.Equal(ApplicationActorAccess.Forbidden, check.Access);
    }

    [UnitTheory]
    [InlineData("revoked")]
    [InlineData("expired")]
    [InlineData("applicationDeleted")]
    [InlineData("scopeDeleted")]
    [InlineData("suspended")]
    public async Task GivenATokenThatIsNoLongerLive_WhenChecked_ThenNotAccepted(string cause)
    {
        // Given
        var credential = await SeedAsync(
            revokedAt: cause == "revoked" ? DateTime.UtcNow.AddMinutes(-1) : null,
            expiresAt: cause == "expired" ? DateTime.UtcNow.AddMinutes(-1) : null,
            applicationDeleted: cause == "applicationDeleted",
            scopeDeleted: cause == "scopeDeleted",
            accountStatus: cause == "suspended" ? CustomerAccountStatuses.Suspended : null);

        // When
        var check = await Checker().CheckInvitationsAsync(TokenOf(credential), credential.Application.Scope.PublicId);

        // Then
        Assert.Equal(ApplicationActorAccess.NotAccepted, check.Access);
        Assert.Null(check.Application);
    }

    [UnitFact]
    public async Task GivenATokenNamingAnotherScopeThanTheApplications_WhenChecked_ThenNotAccepted()
    {
        // Given a token whose scope claim disagrees with the application's scope
        var credential = await SeedAsync();
        var otherScope = Guid.NewGuid();

        // When it aims at the scope its claim names
        var check = await Checker().CheckInvitationsAsync(TokenOf(credential, otherScope), otherScope);

        // Then the token itself is not honoured
        Assert.Equal(ApplicationActorAccess.NotAccepted, check.Access);
    }

    [UnitFact]
    public async Task GivenALiveApplication_WhenFound_ThenItsCredentialAndPermissionAreReturned()
    {
        // Given
        var credential = await SeedAsync(mayInvite: false);

        // When
        var live = await Checker().FindLiveAsync(TokenOf(credential));

        // Then
        Assert.NotNull(live);
        Assert.Equal(credential.PublicId, live.CredentialPublicId);
        Assert.Equal(credential.Application.Scope.PublicId, live.ScopePublicId);
        Assert.False(live.CanSendRegistrationInvitations);
    }
}
