using ArturRios.Heimdall.Command.Auditing;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Input.Validation;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Email;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Util.Http;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using Moq;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for SendRegistrationInvitationsCommandHandler (UC-64, FR-RI-08, FR-RI-12 to FR-RI-15): the
// request's bounds (AF-64a to AF-64c), the scope and its ownership (AF-64d, AF-64e), the target's mode
// (AF-64f), each address's outcome in the order given (AF-64g to AF-64i), the email's link base, the
// re-invite that revokes the earlier code, and one audit entry per invitation sent. The role gates of the
// two routes are the controller's, covered by RegistrationInvitationControllerSendTests.
public class SendRegistrationInvitationsCommandHandlerTests
{
    private readonly AsyncFakeRepository<Scope, long> _scopes = new();
    private readonly AsyncFakeRepository<SystemSettings, long> _settings = new();
    private readonly AsyncFakeRepository<Person, long> _persons = new();
    private readonly AsyncFakeRepository<GoogleUser, long> _googleUsers = new();
    private readonly AsyncFakeRepository<RegistrationInvitation, long> _invitations = new();
    private readonly RecordingRegistrationInvitationSender _sender = new();
    private readonly Mock<IWaitingList> _waitingList = new();

    private readonly Mock<IApplicationActorChecker> _applications = new(MockBehavior.Strict);

    private SendRegistrationInvitationsCommandHandler Handler(bool owner = true, string? cooldownSeconds = null)
    {
        var ownership = new Mock<IScopeOwnershipChecker>();
        ownership
            .Setup(c => c.CheckAsync(It.IsAny<int>(), It.IsAny<Guid>(), It.IsAny<long>(), ScopeIntents.Change, It.IsAny<CancellationToken>()))
            .ReturnsAsync(owner ? ScopeAccess.Allowed : ScopeAccess.Denied);

        return new SendRegistrationInvitationsCommandHandler(
            new SendRegistrationInvitationsCommandValidator(), _scopes, _settings, _persons, _googleUsers, _invitations,
            ownership.Object, _applications.Object, new InMemoryRegistrationInvitations(_invitations), _sender,
            _waitingList.Object, AdminEmailOptions.From(cooldownSeconds));
    }

    private async Task<Scope> ScopeAsync(
        RegistrationModes mode = RegistrationModes.InviteOnly, bool isDeleted = false, string? invitationUrl = null)
    {
        var scope = new Scope
        {
            PublicId = Guid.NewGuid(),
            Name = "Acme",
            RegistrationMode = mode,
            IsDeleted = isDeleted,
            RegistrationInvitationUrl = invitationUrl
        };
        await _scopes.CreateAsync(scope);
        return scope;
    }

    private async Task HeimdallAsync(RegistrationModes mode)
    {
        // The fake numbers rows from 1, which is the singleton's id.
        await _settings.CreateAsync(new SystemSettings { RegistrationMode = mode });
    }

    private async Task<Person> PersonAsync(
        string email, Roles role = Roles.User, Scope? memberOf = null, bool isDeleted = false, string name = "Ada")
    {
        var person = new Person
        {
            PublicId = Guid.NewGuid(),
            Name = name,
            Email = email,
            RoleId = (long)role,
            IsDeleted = isDeleted
        };
        await _persons.CreateAsync(person);

        if (memberOf is not null)
        {
            person.ScopeMembership = new ScopeUser { ScopeId = memberOf.Id, PersonId = person.Id };
        }

        return person;
    }

    private static SendRegistrationInvitationsCommand Command(
        Guid? scopeId, IEnumerable<string> emails, int? lifetimeInSeconds = null,
        Roles actingRole = Roles.SystemAdmin, Guid? actingPersonId = null, string? kind = null,
        string? plan = null, DateTime? until = null) => new()
        {
            ScopeId = scopeId,
            // A Heimdall send names its kind (FR-RI-25): a System Admin's unless the test says otherwise.
            Kind = kind ?? (scopeId is null ? "systemAdmin" : null),
            ComplimentaryPlan = plan,
            ComplimentaryUntil = until,
            Emails = [.. emails],
            LifetimeInSeconds = lifetimeInSeconds,
            ActingRole = (int)actingRole,
            ActingPersonId = actingPersonId ?? Guid.NewGuid()
        };

    private static int StatusOf(string message) => RegistrationInvitationMessageMap.StatusCodes[message];

    [UnitFact]
    public async Task GivenThreeAddressesOneTakenOneMalformed_WhenSent_ThenSentAlreadyRegisteredInvalid()
    {
        // Given a scope member holding one address, in another case
        var scope = await ScopeAsync();
        await PersonAsync("Taken@Test.local", memberOf: scope);

        // When
        var output = await Handler().HandleAsync(
            Command(scope.PublicId, ["new@test.local", "taken@test.local", "not-an-address"]));

        // Then one result per address, in the order given
        Assert.True(output.Success);
        Assert.Contains(RegistrationInvitationMessages.InvitationsProcessed, output.Messages);
        Assert.Equal(HttpStatusCodes.Ok, StatusOf(RegistrationInvitationMessages.InvitationsProcessed));
        var results = output.Data!.Results;
        Assert.Equal(
            [InvitationSendOutcomes.Sent, InvitationSendOutcomes.AlreadyRegistered, InvitationSendOutcomes.Invalid],
            results.Select(result => result.Outcome));
        Assert.Equal(["new@test.local", "taken@test.local", "not-an-address"], results.Select(result => result.Email));

        var stored = Assert.Single(_invitations.Query());
        Assert.Equal(stored.PublicId, results[0].InvitationId);
        Assert.Equal(stored.ExpiresAt, results[0].ExpiresAt);
        Assert.Null(results[1].InvitationId);
        Assert.Null(results[2].InvitationId);
        Assert.Equal(scope.Id, stored.ScopeId);
        Assert.Equal("new@test.local", stored.Email);

        // Only the Sent address is mailed, and only the digest of its code is stored
        var email = Assert.Single(_sender.Sent);
        Assert.Equal("new@test.local", email.To);
        Assert.Equal(InvitationCode.HashOf(email.Code), stored.CodeHash);
        Assert.NotEqual(email.Code, stored.CodeHash);
    }

    [UnitFact]
    public async Task GivenFiftyOneAddresses_WhenSent_ThenBadRequest()
    {
        // Given
        var scope = await ScopeAsync();
        var emails = Enumerable.Range(0, 51).Select(i => $"person{i}@test.local");

        // When
        var output = await Handler().HandleAsync(Command(scope.PublicId, emails));

        // Then (AF-64b) nothing is stored or sent
        Assert.False(output.Success);
        Assert.Contains(RegistrationInvitationMessages.TooManyEmails, output.Errors);
        Assert.Equal(HttpStatusCodes.BadRequest, StatusOf(RegistrationInvitationMessages.TooManyEmails));
        Assert.Empty(_invitations.Query());
        Assert.Empty(_sender.Sent);
    }

    [UnitFact]
    public async Task GivenNoAddress_WhenSent_ThenBadRequest()
    {
        // Given
        var scope = await ScopeAsync();

        // When
        var output = await Handler().HandleAsync(Command(scope.PublicId, []));

        // Then (AF-64a)
        Assert.False(output.Success);
        Assert.Contains(RegistrationInvitationMessages.EmailsRequired, output.Errors);
        Assert.Equal(HttpStatusCodes.BadRequest, StatusOf(RegistrationInvitationMessages.EmailsRequired));
        Assert.Empty(_sender.Sent);
    }

    [UnitTheory]
    [InlineData(3599)]
    [InlineData(2592001)]
    public async Task GivenLifetime3599Or2592001_WhenSent_ThenBadRequest(int lifetime)
    {
        // Given
        var scope = await ScopeAsync();

        // When
        var output = await Handler().HandleAsync(Command(scope.PublicId, ["new@test.local"], lifetime));

        // Then (AF-64c) refused, not clamped
        Assert.False(output.Success);
        Assert.Contains(RegistrationInvitationMessages.LifetimeOutOfRange, output.Errors);
        Assert.Equal(HttpStatusCodes.BadRequest, StatusOf(RegistrationInvitationMessages.LifetimeOutOfRange));
        Assert.Empty(_invitations.Query());
        Assert.Empty(_sender.Sent);
    }

    [UnitTheory]
    [InlineData(3600)]
    [InlineData(2592000)]
    public async Task GivenALifetimeAtABound_WhenSent_ThenTheInvitationExpiresThatLongAfterItWasCreated(int lifetime)
    {
        // Given
        var scope = await ScopeAsync();

        // When
        var output = await Handler().HandleAsync(Command(scope.PublicId, ["new@test.local"], lifetime));

        // Then
        Assert.True(output.Success);
        var stored = Assert.Single(_invitations.Query());
        Assert.Equal(TimeSpan.FromSeconds(lifetime), stored.ExpiresAt - stored.CreatedAt);
    }

    [UnitFact]
    public async Task GivenNoLifetime_WhenSent_ThenExpiresInSevenDays()
    {
        // Given
        var scope = await ScopeAsync();

        // When
        var output = await Handler().HandleAsync(Command(scope.PublicId, ["new@test.local"]));

        // Then
        Assert.True(output.Success);
        var stored = Assert.Single(_invitations.Query());
        Assert.Equal(TimeSpan.FromDays(7), stored.ExpiresAt - stored.CreatedAt);
        Assert.Equal(stored.ExpiresAt, Assert.Single(_sender.Sent).ExpiresAt);
    }

    [UnitTheory]
    [InlineData(RegistrationModes.OpenWithoutInvites)]
    [InlineData(RegistrationModes.Closed)]
    public async Task GivenAScopeInOpenWithoutInvites_WhenSent_ThenConflict(RegistrationModes mode)
    {
        // Given
        var scope = await ScopeAsync(mode);

        // When
        var output = await Handler().HandleAsync(Command(scope.PublicId, ["new@test.local"]));

        // Then (AF-64f) nothing is sent
        Assert.False(output.Success);
        Assert.Contains(RegistrationInvitationMessages.InvitationsNotAccepted, output.Errors);
        Assert.Equal(HttpStatusCodes.Conflict, StatusOf(RegistrationInvitationMessages.InvitationsNotAccepted));
        Assert.Empty(_invitations.Query());
        Assert.Empty(_sender.Sent);
    }

    [UnitFact]
    public async Task GivenAScopeOpenWithInvites_WhenSent_ThenSent()
    {
        // Given
        var scope = await ScopeAsync(RegistrationModes.OpenWithInvites);

        // When
        var output = await Handler().HandleAsync(Command(scope.PublicId, ["new@test.local"]));

        // Then
        Assert.True(output.Success);
        Assert.Equal(InvitationSendOutcomes.Sent, Assert.Single(output.Data!.Results).Outcome);
    }

    [UnitFact]
    public async Task GivenHeimdallClosed_WhenSent_ThenConflict()
    {
        // Given
        await HeimdallAsync(RegistrationModes.Closed);

        // When
        var output = await Handler().HandleAsync(Command(null, ["new@test.local"]));

        // Then (AF-64f)
        Assert.False(output.Success);
        Assert.Contains(RegistrationInvitationMessages.InvitationsNotAccepted, output.Errors);
        Assert.Empty(_invitations.Query());
        Assert.Empty(_sender.Sent);
    }

    [UnitFact]
    public async Task GivenHeimdallInviteOnly_WhenSent_ThenAHeimdallInvitationWithNoScopeAndNoLinkBase()
    {
        // Given
        await HeimdallAsync(RegistrationModes.InviteOnly);
        var inviter = await PersonAsync("grace@test.local", Roles.SystemAdmin, name: "Grace");

        // When
        var output = await Handler().HandleAsync(Command(null, ["new@test.local"], actingPersonId: inviter.PublicId));

        // Then
        Assert.True(output.Success);
        var stored = Assert.Single(_invitations.Query());
        Assert.Null(stored.ScopeId);
        Assert.Equal(inviter.Id, stored.InvitedByPersonId);
        var email = Assert.Single(_sender.Sent);
        Assert.Null(email.ScopeId);
        Assert.Null(email.ScopeLinkBase);
        Assert.Equal("Heimdall", email.TargetName);
        Assert.Equal("Grace", email.InviterName);
    }

    [UnitTheory]
    [InlineData(Roles.SystemAdmin)]
    [InlineData(Roles.ScopeAdmin)]
    public async Task GivenAnAdministratorHoldingTheAddress_WhenSentToHeimdall_ThenAlreadyRegistered(Roles role)
    {
        // Given
        await HeimdallAsync(RegistrationModes.InviteOnly);
        await PersonAsync("Admin@Test.local", role);

        // When
        var output = await Handler().HandleAsync(Command(null, ["admin@test.local"]));

        // Then
        Assert.Equal(InvitationSendOutcomes.AlreadyRegistered, Assert.Single(output.Data!.Results).Outcome);
        Assert.Empty(_sender.Sent);
    }

    [UnitFact]
    public async Task GivenAUserOrADeletedAdministratorHoldingTheAddress_WhenSentToHeimdall_ThenSent()
    {
        // Given — only a live ScopeAdmin or SystemAdmin holds an address in Heimdall
        await HeimdallAsync(RegistrationModes.InviteOnly);
        var scope = await ScopeAsync();
        await PersonAsync("user@test.local", Roles.User, memberOf: scope);
        await PersonAsync("gone@test.local", Roles.SystemAdmin, isDeleted: true);

        // When
        var output = await Handler().HandleAsync(Command(null, ["user@test.local", "gone@test.local"]));

        // Then
        Assert.All(output.Data!.Results, result => Assert.Equal(InvitationSendOutcomes.Sent, result.Outcome));
    }

    [UnitFact]
    public async Task GivenAGoogleUserOfTheScopeHoldingTheAddress_WhenSent_ThenAlreadyRegistered()
    {
        // Given
        var scope = await ScopeAsync();
        await _googleUsers.CreateAsync(new GoogleUser { ScopeId = scope.Id, Email = "Google@Test.local", GoogleId = "g-1" });

        // When
        var output = await Handler().HandleAsync(Command(scope.PublicId, ["google@test.local"]));

        // Then
        Assert.Equal(InvitationSendOutcomes.AlreadyRegistered, Assert.Single(output.Data!.Results).Outcome);
    }

    [UnitFact]
    public async Task GivenTheAddressHeldInAnotherScopeOrByADeletedMember_WhenSent_ThenSent()
    {
        // Given
        var scope = await ScopeAsync();
        var other = await ScopeAsync();
        await PersonAsync("elsewhere@test.local", memberOf: other);
        await PersonAsync("deleted@test.local", memberOf: scope, isDeleted: true);
        await _googleUsers.CreateAsync(new GoogleUser { ScopeId = other.Id, Email = "google@test.local", GoogleId = "g-2" });

        // When
        var output = await Handler().HandleAsync(
            Command(scope.PublicId, ["elsewhere@test.local", "deleted@test.local", "google@test.local"]));

        // Then
        Assert.All(output.Data!.Results, result => Assert.Equal(InvitationSendOutcomes.Sent, result.Outcome));
        Assert.Equal(3, _sender.Sent.Count);
    }

    [UnitFact]
    public async Task GivenAnAddressInvitedOneMinuteAgo_WhenSentAgain_ThenCoolingDownAndNoEmail()
    {
        // Given
        var scope = await ScopeAsync();
        var earlier = new RegistrationInvitation
        {
            ScopeId = scope.Id,
            Kind = RegistrationInvitationKinds.ScopeUser,
            Email = "New@Test.local",
            CodeHash = "earlier",
            CreatedAt = DateTime.UtcNow.AddMinutes(-1),
            ExpiresAt = DateTime.UtcNow.AddDays(7)
        };
        await _invitations.CreateAsync(earlier);

        // When
        var output = await Handler().HandleAsync(Command(scope.PublicId, ["new@test.local"]));

        // Then (AF-64i) the earlier code keeps working
        var result = Assert.Single(output.Data!.Results);
        Assert.Equal(InvitationSendOutcomes.CoolingDown, result.Outcome);
        Assert.Null(result.InvitationId);
        Assert.Empty(_sender.Sent);
        Assert.Single(_invitations.Query());
        Assert.Null(earlier.RevokedAt);
    }

    [UnitFact]
    public async Task GivenAnAddressInvitedToAnotherTargetOneMinuteAgo_WhenSent_ThenSent()
    {
        // Given — the cooldown is per target and address
        var scope = await ScopeAsync();
        var other = await ScopeAsync();
        await _invitations.CreateAsync(new RegistrationInvitation
        {
            ScopeId = other.Id,
            Kind = RegistrationInvitationKinds.ScopeUser,
            Email = "new@test.local",
            CodeHash = "other",
            CreatedAt = DateTime.UtcNow.AddMinutes(-1),
            ExpiresAt = DateTime.UtcNow.AddDays(7)
        });

        // When
        var output = await Handler().HandleAsync(Command(scope.PublicId, ["new@test.local"]));

        // Then
        Assert.Equal(InvitationSendOutcomes.Sent, Assert.Single(output.Data!.Results).Outcome);
    }

    [UnitFact]
    public async Task GivenAnOpenInvitationOlderThanTheCooldown_WhenSentAgain_ThenTheEarlierIsRevokedAndANewOneSent()
    {
        // Given
        var scope = await ScopeAsync();
        var earlier = new RegistrationInvitation
        {
            ScopeId = scope.Id,
            Kind = RegistrationInvitationKinds.ScopeUser,
            Email = "new@test.local",
            CodeHash = "earlier",
            CreatedAt = DateTime.UtcNow.AddMinutes(-10),
            ExpiresAt = DateTime.UtcNow.AddDays(7)
        };
        await _invitations.CreateAsync(earlier);

        // When
        var output = await Handler().HandleAsync(Command(scope.PublicId, ["NEW@test.local"]));

        // Then (FR-RI-08) the address holds one working code
        var result = Assert.Single(output.Data!.Results);
        Assert.Equal(InvitationSendOutcomes.Sent, result.Outcome);
        Assert.NotNull(earlier.RevokedAt);
        Assert.Equal(2, _invitations.Query().Count());
        Assert.Single(_invitations.Query(), x => x.RevokedAt == null);
    }

    [UnitFact]
    public async Task GivenTheSameAddressTwiceInDifferentCase_WhenSent_ThenOneInvitation()
    {
        // Given
        var scope = await ScopeAsync();

        // When
        var output = await Handler().HandleAsync(
            Command(scope.PublicId, ["  Ada@Test.local ", "ada@test.local", "ADA@TEST.LOCAL"]));

        // Then the duplicates collapse into the first, trimmed
        var result = Assert.Single(output.Data!.Results);
        Assert.Equal("Ada@Test.local", result.Email);
        Assert.Equal(InvitationSendOutcomes.Sent, result.Outcome);
        Assert.Equal("Ada@Test.local", Assert.Single(_invitations.Query()).Email);
        Assert.Single(_sender.Sent);
    }

    [UnitFact]
    public async Task GivenAScopeWithAnInvitationUrl_WhenSent_ThenTheEmailCarriesTheScopeBase()
    {
        // Given
        var scope = await ScopeAsync(invitationUrl: "https://acme.example/join");
        var owner = await PersonAsync("owner@test.local", Roles.ScopeAdmin, name: "Olivia");

        // When
        await Handler().HandleAsync(
            Command(scope.PublicId, ["new@test.local"], actingRole: Roles.ScopeAdmin, actingPersonId: owner.PublicId));

        // Then
        var email = Assert.Single(_sender.Sent);
        Assert.Equal("https://acme.example/join", email.ScopeLinkBase);
        Assert.Equal(scope.PublicId, email.ScopeId);
        Assert.Equal("Acme", email.TargetName);
        Assert.Equal("Olivia", email.InviterName);
        Assert.Matches("^[0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4}$", email.Code);
    }

    [UnitFact]
    public async Task GivenAScopeWithoutAnInvitationUrl_WhenSent_ThenTheEmailHasNoScopeBase()
    {
        // Given
        var scope = await ScopeAsync();

        // When
        await Handler().HandleAsync(Command(scope.PublicId, ["new@test.local"]));

        // Then the sender falls back to the global base
        var email = Assert.Single(_sender.Sent);
        Assert.Null(email.ScopeLinkBase);
        Assert.Equal(scope.PublicId, email.ScopeId);
        Assert.Equal("An administrator", email.InviterName);
    }

    [UnitFact]
    public async Task GivenANonOwnerScopeAdmin_WhenSent_ThenForbidden()
    {
        // Given
        var scope = await ScopeAsync();

        // When
        var output = await Handler(owner: false).HandleAsync(
            Command(scope.PublicId, ["new@test.local"], actingRole: Roles.ScopeAdmin));

        // Then (AF-64e)
        Assert.False(output.Success);
        Assert.Contains(ScopeMessages.NotScopeOwner, output.Errors);
        Assert.Equal(HttpStatusCodes.Forbidden, StatusOf(ScopeMessages.NotScopeOwner));
        Assert.Empty(_invitations.Query());
        Assert.Empty(_sender.Sent);
    }

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenAMissingOrDeletedScope_WhenSent_ThenNotFound(bool deleted)
    {
        // Given
        var scopeId = deleted ? (await ScopeAsync(isDeleted: true)).PublicId : Guid.NewGuid();

        // When
        var output = await Handler().HandleAsync(Command(scopeId, ["new@test.local"]));

        // Then (AF-64d)
        Assert.False(output.Success);
        Assert.Contains(ScopeMessages.ScopeNotFound, output.Errors);
        Assert.Equal(HttpStatusCodes.NotFound, StatusOf(ScopeMessages.ScopeNotFound));
        Assert.Empty(_sender.Sent);
    }

    [UnitFact]
    public async Task GivenADeletedScopeAndAStranger_WhenSent_ThenNotFoundBeforeForbidden()
    {
        // Given
        var scope = await ScopeAsync(isDeleted: true);

        // When
        var output = await Handler(owner: false).HandleAsync(
            Command(scope.PublicId, ["new@test.local"], actingRole: Roles.ScopeAdmin));

        // Then
        Assert.Contains(ScopeMessages.ScopeNotFound, output.Errors);
    }

    [UnitFact]
    public async Task GivenTwoSentAddressesAndOneRefused_WhenSent_ThenEachSentInvitationIsAuditedWithItsId()
    {
        // Given
        var scope = await ScopeAsync();
        await PersonAsync("taken@test.local", memberOf: scope);

        // When
        var output = await Handler().HandleAsync(
            Command(scope.PublicId, ["a@test.local", "taken@test.local", "b@test.local"]));

        // Then (FR-RI-15) one entry per Sent, the invitation as target, the address nowhere
        var data = output.Data!;
        var sentIds = data.Results.Where(result => result.Outcome == InvitationSendOutcomes.Sent)
            .Select(result => result.InvitationId).ToList();
        IAuditedSideEffects sideEffects = data;
        Assert.Equal(2, sideEffects.AuditedSideEffects().Count());
        var entries = sideEffects.AuditedSideEffectEntries(null).ToList();
        Assert.Equal(sentIds, entries.Select(entry => entry.TargetId));
        Assert.All(entries, entry => Assert.Equal(RegistrationInvitationAuditActions.Sent, entry.Action));
    }

    // FR-RI-25: every invitation has a kind, a customer one may carry a free plan, and sending one marks the
    // address's waiting-list entry invited.

    [UnitFact]
    public async Task GivenAScopeInvitation_WhenSent_ThenItsKindIsScopeUser()
    {
        // Given
        var scope = await ScopeAsync();

        // When
        await Handler().HandleAsync(Command(scope.PublicId, ["new@test.local"]));

        // Then
        Assert.Equal(RegistrationInvitationKinds.ScopeUser, Assert.Single(_invitations.Query()).Kind);
        Assert.Equal(RegistrationInvitationKinds.ScopeUser, Assert.Single(_sender.Sent).Kind);
    }

    [UnitFact]
    public async Task GivenNoKind_WhenSentToHeimdall_Then400KindRequiredAndNothingSent()
    {
        // Given
        await HeimdallAsync(RegistrationModes.InviteOnly);
        var command = Command(null, ["new@test.local"]);
        command.Kind = null;

        // When
        var output = await Handler().HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Equal([RegistrationInvitationMessages.KindRequired], output.Errors);
        Assert.Equal(HttpStatusCodes.BadRequest, StatusOf(RegistrationInvitationMessages.KindRequired));
        Assert.Empty(_invitations.Query());
        Assert.Empty(_sender.Sent);
    }

    [UnitFact]
    public async Task GivenASystemAdminKind_WhenSentToHeimdall_ThenTheInvitationIsForASystemAdmin()
    {
        // Given
        await HeimdallAsync(RegistrationModes.InviteOnly);

        // When
        await Handler().HandleAsync(Command(null, ["new@test.local"], kind: "SystemAdmin"));

        // Then
        var stored = Assert.Single(_invitations.Query());
        Assert.Equal(RegistrationInvitationKinds.SystemAdmin, stored.Kind);
        Assert.Null(stored.ComplimentaryPlanId);
    }

    [UnitFact]
    public async Task GivenKindCustomerWithGrowthUntilNextYear_WhenSent_ThenTheInvitationCarriesTheGrant()
    {
        // Given
        await HeimdallAsync(RegistrationModes.InviteOnly);
        var until = DateTime.UtcNow.AddYears(1);

        // When
        var output = await Handler().HandleAsync(
            Command(null, ["new@test.local"], kind: "customer", plan: "Growth", until: until));

        // Then
        Assert.True(output.Success);
        var stored = Assert.Single(_invitations.Query());
        Assert.Equal(RegistrationInvitationKinds.Customer, stored.Kind);
        Assert.Equal(Plan.GrowthId, stored.ComplimentaryPlanId);
        Assert.Equal(until, stored.ComplimentaryUntil);
        Assert.Equal(RegistrationInvitationKinds.Customer, Assert.Single(_sender.Sent).Kind);
    }

    [UnitFact]
    public async Task GivenAConfirmedWaitingListAddress_WhenACustomerInvitationIsSent_ThenItsEntryIsMarkedInvited()
    {
        // Given
        await HeimdallAsync(RegistrationModes.InviteOnly);

        // When
        await Handler().HandleAsync(Command(null, ["Listed@test.local"], kind: "customer"));

        // Then — as typed: the port matches without regard to case
        _waitingList.Verify(x => x.MarkInvitedAsync("Listed@test.local", It.IsAny<DateTime>()), Times.Once);
    }

    [UnitFact]
    public async Task GivenAnAdministratorInvitation_WhenSentToAListedAddress_ThenTheEntryIsNotMarked()
    {
        // Given
        await HeimdallAsync(RegistrationModes.InviteOnly);

        // When
        await Handler().HandleAsync(Command(null, ["listed@test.local"], kind: "systemAdmin"));

        // Then
        _waitingList.Verify(x => x.MarkInvitedAsync(It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
    }

    [UnitFact]
    public async Task GivenACustomerInvitationToAHeldAddress_WhenSent_ThenTheEntryIsNotMarked()
    {
        // Given — the address already has an account, so nothing is sent to it
        await HeimdallAsync(RegistrationModes.InviteOnly);
        await PersonAsync("admin@test.local", Roles.ScopeAdmin);

        // When
        await Handler().HandleAsync(Command(null, ["admin@test.local"], kind: "customer"));

        // Then
        _waitingList.Verify(x => x.MarkInvitedAsync(It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
    }

    // FR-AP-18, FR-RI-26: an application of the scope sends with its own token once an owner allowed it (UC-83).

    private static readonly ApplicationTokenPrincipal s_token =
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow.AddMinutes(10));

    private void TheGateSays(Scope scope, ApplicationActorAccess access, string name = "Moneta")
    {
        var application = new LiveApplication(
            42, s_token.ApplicationId, name, scope.Id, scope.PublicId, s_token.CredentialId, true);
        _applications
            .Setup(c => c.CheckInvitationsAsync(s_token, scope.PublicId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApplicationActorCheck(
                access, access == ApplicationActorAccess.Allowed ? application : null));
    }

    private static SendRegistrationInvitationsCommand ApplicationCommand(
        Scope scope, IEnumerable<string> emails, int? lifetimeInSeconds = null, string? delivery = null) => new()
        {
            ScopeId = scope.PublicId,
            Emails = [.. emails],
            LifetimeInSeconds = lifetimeInSeconds,
            ActingApplication = s_token,
            Delivery = delivery
        };

    [UnitFact]
    public async Task GivenAnAllowedApplication_WhenSending_ThenTheInvitationNamesTheApplicationAndNoPerson()
    {
        // Given
        var scope = await ScopeAsync(invitationUrl: "https://moneta.test/sign-up");
        TheGateSays(scope, ApplicationActorAccess.Allowed);

        // When
        var output = await Handler().HandleAsync(ApplicationCommand(scope, ["seller@test.local"]));

        // Then it is sent as a person's would be, under the scope's link, with the application as sender
        Assert.True(output.Success);
        Assert.Equal(InvitationSendOutcomes.Sent, Assert.Single(output.Data!.Results).Outcome);
        var stored = Assert.Single(_invitations.Query());
        Assert.Equal(scope.Id, stored.ScopeId);
        Assert.Equal(42, stored.InvitedByApplicationId);
        Assert.Null(stored.InvitedByPersonId);
        Assert.Equal("https://moneta.test/sign-up", Assert.Single(_sender.Sent).ScopeLinkBase);
    }

    [UnitFact]
    public async Task GivenAnAllowedApplication_WhenSending_ThenTheEmailNamesTheApplicationAsInviter()
    {
        // Given
        var scope = await ScopeAsync();
        TheGateSays(scope, ApplicationActorAccess.Allowed, "Moneta");

        // When
        await Handler().HandleAsync(ApplicationCommand(scope, ["seller@test.local"]));

        // Then
        Assert.Equal("Moneta", Assert.Single(_sender.Sent).InviterName);
    }

    [UnitTheory]
    [InlineData(ApplicationActorAccess.Forbidden, HttpStatusCodes.Forbidden)]
    [InlineData(ApplicationActorAccess.NotAccepted, HttpStatusCodes.Unauthorized)]
    public async Task GivenAnApplicationTheGateRefuses_WhenSending_ThenRefusedAndNothingSent(
        ApplicationActorAccess access, int status)
    {
        // Given
        var scope = await ScopeAsync();
        TheGateSays(scope, access);

        // When
        var output = await Handler().HandleAsync(ApplicationCommand(scope, ["seller@test.local"]));

        // Then
        Assert.False(output.Success);
        var message = Assert.Single(output.Errors);
        Assert.Equal(
            access == ApplicationActorAccess.Forbidden
                ? RegistrationInvitationMessages.ApplicationMayNotInvite
                : ApplicationTokenMessages.TokenNotAccepted,
            message);
        Assert.Equal(status, StatusOf(message));
        Assert.Empty(_invitations.Query());
        Assert.Empty(_sender.Sent);
    }

    [UnitFact]
    public async Task GivenAnAllowedApplicationAndAClosedScope_WhenSending_ThenConflict()
    {
        // Given
        var scope = await ScopeAsync(RegistrationModes.Closed);
        TheGateSays(scope, ApplicationActorAccess.Allowed);

        // When
        var output = await Handler().HandleAsync(ApplicationCommand(scope, ["seller@test.local"]));

        // Then (AF-64f)
        Assert.Contains(RegistrationInvitationMessages.InvitationsNotAccepted, output.Errors);
        Assert.Empty(_sender.Sent);
    }

    [UnitFact]
    public async Task GivenAnApplicationAndFiftyOneAddresses_WhenSending_ThenBadRequestBeforeTheGate()
    {
        // Given a gate that would refuse anything it were asked (the strict mock has no setup)
        var scope = await ScopeAsync();

        // When
        var output = await Handler().HandleAsync(
            ApplicationCommand(scope, Enumerable.Range(0, 51).Select(i => $"p{i}@test.local")));

        // Then (AF-64b) the bounds are answered first, as for a person
        Assert.Contains(RegistrationInvitationMessages.TooManyEmails, output.Errors);
    }

    [UnitFact]
    public async Task GivenAnApplicationOnHeimdallsRoute_WhenSending_ThenNotAccepted()
    {
        // Given a command no controller builds: an application aiming at Heimdall itself
        var command = new SendRegistrationInvitationsCommand
        {
            ScopeId = null,
            Kind = "systemAdmin",
            Emails = ["a@test.local"],
            ActingApplication = s_token
        };

        // When
        var output = await Handler().HandleAsync(command);

        // Then
        Assert.Contains(ApplicationTokenMessages.TokenNotAccepted, output.Errors);
        Assert.Empty(_sender.Sent);
    }

    [UnitFact]
    public async Task GivenAPersonsOpenInvitation_WhenAnApplicationInvitesTheSameAddressWithNoCooldown_ThenOnlyItsIsOpen()
    {
        // Given an owner's invitation, under a cooldown of none
        var scope = await ScopeAsync();
        var owner = await PersonAsync("owner@test.local", Roles.ScopeAdmin);
        var earlier = await Handler(cooldownSeconds: "0").HandleAsync(
            Command(scope.PublicId, ["seller@test.local"], actingRole: Roles.ScopeAdmin, actingPersonId: owner.PublicId));
        Assert.True(earlier.Success);
        var personsInvitation = Assert.Single(_invitations.Query());
        TheGateSays(scope, ApplicationActorAccess.Allowed);

        // When the application invites the same address
        var output = await Handler(cooldownSeconds: "0").HandleAsync(ApplicationCommand(scope, ["seller@test.local"]));

        // Then the newest supersedes the older, whoever sent each: one working code
        Assert.Equal(InvitationSendOutcomes.Sent, Assert.Single(output.Data!.Results).Outcome);
        Assert.NotNull(personsInvitation.RevokedAt);
        var open = Assert.Single(_invitations.Query(), x => x.RevokedAt == null);
        Assert.Equal(42, open.InvitedByApplicationId);
    }

    [UnitFact]
    public async Task GivenAnApplicationsOpenInvitation_WhenAnOwnerInvitesTheSameAddressWithNoCooldown_ThenOnlyTheOwnersIsOpen()
    {
        // Given
        var scope = await ScopeAsync();
        var owner = await PersonAsync("owner@test.local", Roles.ScopeAdmin);
        TheGateSays(scope, ApplicationActorAccess.Allowed);
        Assert.True((await Handler(cooldownSeconds: "0").HandleAsync(
            ApplicationCommand(scope, ["seller@test.local"]))).Success);
        var applicationsInvitation = Assert.Single(_invitations.Query());

        // When
        var output = await Handler(cooldownSeconds: "0").HandleAsync(
            Command(scope.PublicId, ["seller@test.local"], actingRole: Roles.ScopeAdmin, actingPersonId: owner.PublicId));

        // Then
        Assert.Equal(InvitationSendOutcomes.Sent, Assert.Single(output.Data!.Results).Outcome);
        Assert.NotNull(applicationsInvitation.RevokedAt);
        var open = Assert.Single(_invitations.Query(), x => x.RevokedAt == null);
        Assert.Equal(owner.Id, open.InvitedByPersonId);
    }

    [UnitFact]
    public async Task GivenAScopeInvitation_WhenSendingByEmail_ThenTheEmailCarriesTheScopeSender()
    {
        // Given
        var scope = await ScopeAsync();
        scope.EmailSenderAddress = "moneta@mg.example.com";
        scope.EmailSenderName = "Moneta";

        // When
        var output = await Handler().HandleAsync(Command(scope.PublicId, ["new@test.local"]));

        // Then
        Assert.True(output.Success);
        Assert.Equal(new EmailSender("moneta@mg.example.com", "Moneta", scope.PublicId), Assert.Single(_sender.Sent).Sender);
    }

    [UnitFact]
    public async Task GivenAHeimdallInvitation_WhenSending_ThenTheEmailHasNoSender()
    {
        // Given
        await HeimdallAsync(RegistrationModes.InviteOnly);
        var inviter = await PersonAsync("grace@test.local", Roles.SystemAdmin, name: "Grace");

        // When
        await Handler().HandleAsync(Command(null, ["new@test.local"], actingPersonId: inviter.PublicId));

        // Then
        Assert.Null(Assert.Single(_sender.Sent).Sender);
    }

    [UnitFact]
    public async Task GivenAnApplicationAskingCaller_WhenSending_ThenNoEmailIsSentAndTheResultCarriesTheCode()
    {
        // Given
        var scope = await ScopeAsync();
        TheGateSays(scope, ApplicationActorAccess.Allowed);

        // When
        var output = await Handler().HandleAsync(ApplicationCommand(scope, ["seller@test.local"], delivery: "caller"));

        // Then
        Assert.True(output.Success);
        var result = Assert.Single(output.Data!.Results);
        Assert.Equal(InvitationSendOutcomes.Sent, result.Outcome);
        Assert.Matches("^[A-Z0-9]{4}(-[A-Z0-9]{4}){3}$", result.Code);
        Assert.Equal(InvitationCode.HashOf(result.Code!), Assert.Single(_invitations.Query()).CodeHash);
        Assert.Empty(_sender.Sent);
    }

    [UnitFact]
    public async Task GivenAnAddressInvitedAMinuteAgo_WhenSendingWithCaller_ThenItIsSentAndTheEarlierCodeRevoked()
    {
        // Given
        var scope = await ScopeAsync();
        TheGateSays(scope, ApplicationActorAccess.Allowed);
        await Handler().HandleAsync(ApplicationCommand(scope, ["seller@test.local"], delivery: "caller"));

        // When
        var output = await Handler().HandleAsync(ApplicationCommand(scope, ["seller@test.local"], delivery: "caller"));

        // Then
        var result = Assert.Single(output.Data!.Results);
        Assert.Equal(InvitationSendOutcomes.Sent, result.Outcome);
        Assert.NotNull(result.Code);
        var invitations = _invitations.Query().OrderBy(x => x.Id).ToList();
        Assert.Equal(2, invitations.Count);
        Assert.NotNull(invitations[0].RevokedAt);
        Assert.Null(invitations[1].RevokedAt);
    }

    [UnitFact]
    public async Task GivenCallerDelivery_WhenSending_ThenTheAuditEntryNamesTheDeliveryWithTheInvitationAsTarget()
    {
        // Given
        var scope = await ScopeAsync();
        TheGateSays(scope, ApplicationActorAccess.Allowed);

        // When
        var output = await Handler().HandleAsync(ApplicationCommand(scope, ["seller@test.local"], delivery: "caller"));

        // Then: the delivery is in the entry (FR-RI-15, FR-RI-28); the code and the address are not
        IAuditedSideEffects sideEffects = output.Data!;
        var entry = Assert.Single(sideEffects.AuditedSideEffectEntries(null));
        Assert.Equal(RegistrationInvitationAuditActions.SentToCaller, entry.Action);
        Assert.Equal(Assert.Single(output.Data!.Results).InvitationId, entry.TargetId);
        Assert.Equal([RegistrationInvitationAuditActions.SentToCaller], sideEffects.AuditedSideEffects());
    }

    [UnitFact]
    public async Task GivenACodeGivenToTheCallerAMinuteAgo_WhenTheAddressIsEmailed_ThenItIsSentNotCoolingDown()
    {
        // Given: the cooldown bounds mails (AF-64i), and a caller-delivered code mailed nothing (FR-RI-28).
        var scope = await ScopeAsync();
        TheGateSays(scope, ApplicationActorAccess.Allowed);
        await Handler().HandleAsync(ApplicationCommand(scope, ["seller@test.local"], delivery: "caller"));

        // When
        var output = await Handler().HandleAsync(ApplicationCommand(scope, ["seller@test.local"], delivery: "email"));

        // Then
        Assert.Equal(InvitationSendOutcomes.Sent, Assert.Single(output.Data!.Results).Outcome);
        Assert.Single(_sender.Sent);
    }

    [UnitFact]
    public async Task GivenAnAlreadyRegisteredAddress_WhenSendingWithCaller_ThenNoCodeIsReturned()
    {
        // Given
        var scope = await ScopeAsync();
        TheGateSays(scope, ApplicationActorAccess.Allowed);
        await PersonAsync("taken@test.local", memberOf: scope);

        // When
        var output = await Handler().HandleAsync(ApplicationCommand(scope, ["taken@test.local"], delivery: "caller"));

        // Then
        var result = Assert.Single(output.Data!.Results);
        Assert.Equal(InvitationSendOutcomes.AlreadyRegistered, result.Outcome);
        Assert.Null(result.Code);
    }

    [UnitFact]
    public async Task GivenEmailDelivery_WhenSending_ThenTheResultHasNoCode()
    {
        // Given
        var scope = await ScopeAsync();
        TheGateSays(scope, ApplicationActorAccess.Allowed);

        // When
        var output = await Handler().HandleAsync(ApplicationCommand(scope, ["seller@test.local"], delivery: "email"));

        // Then
        Assert.Null(Assert.Single(output.Data!.Results).Code);
        Assert.Single(_sender.Sent);
        Assert.Equal(RegistrationInvitationDeliveries.Email, Assert.Single(_invitations.Query()).Delivery);
    }

    [UnitFact]
    public async Task GivenCallerDelivery_WhenSending_ThenTheInvitationRecordsCaller()
    {
        // Given
        var scope = await ScopeAsync();
        TheGateSays(scope, ApplicationActorAccess.Allowed);

        // When
        await Handler().HandleAsync(ApplicationCommand(scope, ["seller@test.local"], delivery: "Caller"));

        // Then
        Assert.Equal(RegistrationInvitationDeliveries.Caller, Assert.Single(_invitations.Query()).Delivery);
    }
}
