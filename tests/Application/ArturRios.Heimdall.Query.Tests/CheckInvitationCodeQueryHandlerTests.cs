using ArturRios.Data.Relational.Core.Entities;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Query.Handlers;
using ArturRios.Heimdall.Query.Input;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;

namespace ArturRios.Heimdall.Query.Tests;

// Unit tests for CheckInvitationCodeQueryHandler (UC-67, FR-RI-18) and GetRegistrationModeQueryHandler
// (FR-RI-19): one answer for every cause of refusal, the target named must be the invitation's and accept
// invitations now, the code is matched by its canonical form, and a check writes nothing.
public class CheckInvitationCodeQueryHandlerTests
{
    private static readonly DateTime s_now = DateTime.UtcNow;

    private readonly AsyncFakeRepository<Scope, long> _scopes = new();
    private readonly AsyncFakeRepository<SystemSettings, long> _settings = new();
    private readonly AsyncFakeRepository<RegistrationInvitation, long> _invitations = new();

    private CheckInvitationCodeQueryHandler Handler() => new(_invitations, _scopes, _settings);

    private async Task<Scope> ScopeAsync(RegistrationModes mode = RegistrationModes.InviteOnly, bool isDeleted = false)
    {
        var scope = new Scope { PublicId = Guid.NewGuid(), Name = "Acme", RegistrationMode = mode, IsDeleted = isDeleted };
        await _scopes.CreateAsync(scope);
        return scope;
    }

    private async Task<IssuedInvitationCode> InvitationAsync(
        Scope? scope, DateTime? expiresAt = null, DateTime? usedAt = null, DateTime? revokedAt = null, int failedAttempts = 0)
    {
        var code = InvitationCode.New();
        await _invitations.CreateAsync(new RegistrationInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scope?.Id,
            Kind = scope?.Id is null ? RegistrationInvitationKinds.SystemAdmin : RegistrationInvitationKinds.ScopeUser,
            Email = "invitee@test.local",
            CodeHash = code.Hash,
            CreatedAt = s_now.AddMinutes(-1),
            ExpiresAt = expiresAt ?? s_now.AddDays(1),
            UsedAt = usedAt,
            RevokedAt = revokedAt,
            FailedAttempts = failedAttempts
        });
        return code;
    }

    private async Task<bool> ValidAsync(string? code, Scope? scope)
    {
        var output = await Handler().HandleAsync(new CheckInvitationCodeQuery { Code = code, ScopeId = scope?.PublicId });

        Assert.True(output.Success);

        if (!output.Data!.Valid)
        {
            Assert.Null(output.Data.ExpiresAt);
        }

        return output.Data.Valid;
    }

    [UnitFact]
    public async Task GivenAValidCode_WhenCheckedForItsScope_ThenValidWithItsExpiry()
    {
        // Given
        var scope = await ScopeAsync();
        var expiresAt = s_now.AddHours(5);
        var code = await InvitationAsync(scope, expiresAt);

        // When
        var output = await Handler().HandleAsync(new CheckInvitationCodeQuery { Code = code.Display.ToLowerInvariant(), ScopeId = scope.PublicId });

        // Then the lower-cased, hyphenated form matches too
        Assert.True(output.Data!.Valid);
        Assert.Equal(expiresAt, output.Data.ExpiresAt);
    }

    [UnitFact]
    public async Task GivenAValidCodeForScopeA_WhenCheckedForScopeB_ThenInvalid()
    {
        // Given
        var scopeA = await ScopeAsync();
        var scopeB = await ScopeAsync();
        var code = await InvitationAsync(scopeA);

        // When / Then
        Assert.False(await ValidAsync(code.Display, scopeB));
    }

    [UnitFact]
    public async Task GivenAHeimdallCode_WhenCheckedForAScope_ThenInvalid()
    {
        // Given
        var scope = await ScopeAsync();
        await _settings.CreateAsync(new SystemSettings { RegistrationMode = RegistrationModes.InviteOnly });
        var code = await InvitationAsync(null);

        // When / Then
        Assert.False(await ValidAsync(code.Display, scope));
        Assert.True(await ValidAsync(code.Display, null));
    }

    [UnitFact]
    public async Task GivenAScopeCode_WhenCheckedWithoutAScope_ThenInvalid()
    {
        // Given
        var scope = await ScopeAsync();
        await _settings.CreateAsync(new SystemSettings { RegistrationMode = RegistrationModes.InviteOnly });
        var code = await InvitationAsync(scope);

        // When / Then
        Assert.False(await ValidAsync(code.Display, null));
    }

    [UnitFact]
    public async Task GivenAValidCodeAndScopeSwitchedToOpenWithoutInvites_WhenChecked_ThenInvalid()
    {
        // Given
        var scope = await ScopeAsync(RegistrationModes.OpenWithoutInvites);
        var code = await InvitationAsync(scope);

        // When / Then
        Assert.False(await ValidAsync(code.Display, scope));
    }

    [UnitFact]
    public async Task GivenAHeimdallClosedMode_WhenAHeimdallCodeIsChecked_ThenInvalid()
    {
        // Given
        await _settings.CreateAsync(new SystemSettings { RegistrationMode = RegistrationModes.Closed });
        var code = await InvitationAsync(null);

        // When / Then
        Assert.False(await ValidAsync(code.Display, null));
    }

    [UnitFact]
    public async Task GivenADeletedScope_WhenItsCodeIsChecked_ThenInvalid()
    {
        // Given
        var scope = await ScopeAsync(isDeleted: true);
        var code = await InvitationAsync(scope);

        // When / Then
        Assert.False(await ValidAsync(code.Display, scope));
    }

    [UnitFact]
    public async Task GivenCodesThatAreNotOpen_WhenChecked_ThenEachIsInvalid()
    {
        // Given used, revoked, expired and exhausted invitations
        var scope = await ScopeAsync();
        var used = await InvitationAsync(scope, usedAt: s_now);
        var revoked = await InvitationAsync(scope, revokedAt: s_now);
        var expired = await InvitationAsync(scope, expiresAt: s_now.AddSeconds(-1));
        var exhausted = await InvitationAsync(scope, failedAttempts: RegistrationInvitation.MaxFailedAttempts);

        // When / Then
        foreach (var code in new[] { used, revoked, expired, exhausted })
        {
            Assert.False(await ValidAsync(code.Display, scope));
        }
    }

    [UnitFact]
    public async Task GivenNoCodeOrAnUnknownOne_WhenChecked_ThenInvalid()
    {
        // Given
        var scope = await ScopeAsync();
        await InvitationAsync(scope);

        // When / Then
        Assert.False(await ValidAsync(null, scope));
        Assert.False(await ValidAsync("", scope));
        Assert.False(await ValidAsync("too-short", scope));
        Assert.False(await ValidAsync(InvitationCode.New().Display, scope));
    }

    [UnitFact]
    public async Task GivenAValidCode_WhenCheckedRepeatedly_ThenNoAttemptIsCharged()
    {
        // Given
        var scope = await ScopeAsync();
        var otherScope = await ScopeAsync();
        var code = await InvitationAsync(scope);

        // When checked wrongly many times
        for (var i = 0; i < 10; i++)
        {
            await ValidAsync(code.Display, otherScope);
        }

        // Then it still works and nothing was charged
        Assert.True(await ValidAsync(code.Display, scope));
        Assert.All(_invitations.Query(), invitation => Assert.Equal(0, invitation.FailedAttempts));
    }

    [UnitFact]
    public async Task GivenADeletedOrMissingScope_WhenModeIsLookedUp_ThenClosed()
    {
        // Given a deleted scope that was open, and an id nobody holds
        var deleted = await ScopeAsync(RegistrationModes.OpenWithInvites, isDeleted: true);
        var handler = new GetRegistrationModeQueryHandler(_scopes, _settings);

        // When
        var deletedMode = await handler.HandleAsync(new GetRegistrationModeQuery { ScopeId = deleted.PublicId });
        var missingMode = await handler.HandleAsync(new GetRegistrationModeQuery { ScopeId = Guid.NewGuid() });

        // Then
        Assert.Equal(RegistrationModes.Closed, deletedMode.Data!.Mode);
        Assert.Equal(RegistrationModes.Closed, missingMode.Data!.Mode);
    }

    [UnitFact]
    public async Task GivenALiveScopeAndHeimdall_WhenModeIsLookedUp_ThenEachAnswersItsOwn()
    {
        // Given
        var scope = await ScopeAsync(RegistrationModes.OpenWithInvites);
        await _settings.CreateAsync(new SystemSettings { RegistrationMode = RegistrationModes.InviteOnly });
        var handler = new GetRegistrationModeQueryHandler(_scopes, _settings);

        // When
        var scopeMode = await handler.HandleAsync(new GetRegistrationModeQuery { ScopeId = scope.PublicId });
        var heimdallMode = await handler.HandleAsync(new GetRegistrationModeQuery());

        // Then
        Assert.Equal(RegistrationModes.OpenWithInvites, scopeMode.Data!.Mode);
        Assert.Equal(RegistrationModes.InviteOnly, heimdallMode.Data!.Mode);
    }
}
