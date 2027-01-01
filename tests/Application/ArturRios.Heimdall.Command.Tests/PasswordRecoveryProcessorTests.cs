using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for PasswordRecoveryProcessor (UC-12 steps 2 to 4, run after the caller has been
// answered). The caller's answer is the same on every path and is the handler's business; what is
// left to test here is whether a token is issued, and for whom. AF-12a is the case where none is, and
// so is a request inside the per-person cooldown (FR-PR-07): one reset link per person per
// HEIMDALL_ADMIN_EMAIL_COOLDOWN_IN_SECONDS, however many anonymous requests name the address.
public class PasswordRecoveryProcessorTests
{
    private static Scope Scope(long id, bool isDeleted = false) => new()
    {
        Id = id,
        PublicId = Guid.NewGuid(),
        Name = $"scope-{id}",
        IsDeleted = isDeleted
    };

    private static Person Person(long id, string email, Roles role, bool isDeleted = false) => new()
    {
        Id = id,
        PublicId = Guid.NewGuid(),
        Name = $"person-{id}",
        Email = email,
        RoleId = (long)role,
        IsDeleted = isDeleted
    };

    private static Person User(long id, string email, Scope scope, bool isDeleted = false)
    {
        var person = Person(id, email, Roles.User, isDeleted);
        person.ScopeId = scope.Id;
        person.ScopeMembership = new ScopeUser { ScopeId = scope.Id, Scope = scope };
        return person;
    }

    private static Person ScopeAdmin(long id, string email, params Scope[] owned)
    {
        var person = Person(id, email, Roles.ScopeAdmin);
        person.ScopeOwnerships =
        [
            .. owned
                .Select(scope => new ScopeOwner { ScopeId = scope.Id, Scope = scope })
        ];
        return person;
    }

    private static async Task<AsyncFakeRepository<Person, long>> PersonsWith(params Person[] persons)
    {
        var repository = new AsyncFakeRepository<Person, long>();

        foreach (var person in persons)
        {
            await repository.CreateAsync(person);
        }

        return repository;
    }

    /// <summary>
    ///     Records who a token was issued for, so a test can assert on the one thing that separates
    ///     the main flow from AF-12a. A <c>null</c> <see cref="Recipient" /> is the assertion that
    ///     nothing was issued and no email attempted.
    /// </summary>
    private sealed class RecordingResetService : IPasswordResetService
    {
        public Person? Recipient { get; private set; }

        /// <summary>The scope a Scope Admin's link was issued through (FR-PR-09); <c>null</c> for any other.</summary>
        public long? OwnedScopeId { get; private set; }

        /// <summary>When set, the token is not stored: the errors of the write, and nothing mailed.</summary>
        public LinkIssueResult Result { get; init; } = LinkIssueResult.Sent;

        public Task<LinkIssueResult> IssueAndSendAsync(Person person)
        {
            Recipient = person;

            return Task.FromResult(Result);
        }

        public Task<LinkIssueResult> IssueAndSendForOwnedScopeAsync(Person admin, long scopeId)
        {
            Recipient = admin;
            OwnedScopeId = scopeId;

            return Task.FromResult(Result);
        }
    }

    private static readonly PasswordResetOptions s_resetOptions = new() { TokenLifetime = TimeSpan.FromHours(1) };

    private static PasswordRecoveryProcessor ProcessorFor(
        AsyncFakeRepository<Person, long> persons,
        IPasswordResetService passwordReset,
        AsyncFakeRepository<PasswordResetToken, long>? tokens = null,
        TimeSpan? cooldown = null) =>
        new(persons, tokens ?? new AsyncFakeRepository<PasswordResetToken, long>(), passwordReset, s_resetOptions,
            new AdminEmailOptions { Cooldown = cooldown ?? TimeSpan.FromMinutes(5) },
            NullLogger<PasswordRecoveryProcessor>.Instance);

    /// <summary>A reset token for <paramref name="person" /> issued <paramref name="age" /> ago.</summary>
    private static async Task<AsyncFakeRepository<PasswordResetToken, long>> TokensIssuedAsync(Person person, TimeSpan age)
    {
        var tokens = new AsyncFakeRepository<PasswordResetToken, long>();
        await tokens.CreateAsync(new PasswordResetToken
        {
            PersonId = person.Id,
            TokenHash = Guid.NewGuid().ToString("N"),
            ExpiresAt = DateTime.UtcNow + s_resetOptions.TokenLifetime - age
        });

        return tokens;
    }

    private static PasswordRecoveryRequest Request(string email, Guid? scopeId = null) => new(email, scopeId);

    private static PasswordRecoveryRequest ScopeAdminRequest(string email, Guid? scopeId) => new(email, scopeId, ScopeAdmin: true);

    [UnitFact]
    public async Task GivenUserWithMatchingScope_WhenProcessingRecovery_ThenTokenIsIssuedForThem()
    {
        // Given a User of a live scope
        var scope = Scope(1);
        var person = User(10, "user@test.local", scope);
        var persons = await PersonsWith(person);
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset)
            .ProcessAsync(Request("user@test.local", scope.PublicId));

        // Then
        Assert.Same(person, passwordReset.Recipient);
    }

    [UnitFact]
    public async Task GivenScopeAdminWithoutScopeId_WhenProcessingRecovery_ThenTokenIsIssuedForThem()
    {
        // Given a ScopeAdmin owning a live scope, recovering without naming one
        var person = ScopeAdmin(10, "admin@test.local", Scope(1));
        var persons = await PersonsWith(person);
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset).ProcessAsync(Request("admin@test.local"));

        // Then
        Assert.Same(person, passwordReset.Recipient);
    }

    [UnitFact]
    public async Task GivenSystemAdmin_WhenProcessingRecovery_ThenTokenIsIssuedForThem()
    {
        // Given a SystemAdmin, who belongs to no scope and so has none that could be deleted
        var person = Person(10, "root@test.local", Roles.SystemAdmin);
        var persons = await PersonsWith(person);
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset).ProcessAsync(Request("root@test.local"));

        // Then
        Assert.Same(person, passwordReset.Recipient);
    }

    [UnitFact]
    public async Task GivenEmailInDifferentCase_WhenProcessingRecovery_ThenTokenIsIssuedForThem()
    {
        // Given the stored email differs only in case from the submitted one — the same
        // case-insensitive comparison that governs uniqueness and login
        var person = Person(10, "Admin@Test.Local", Roles.SystemAdmin);
        var persons = await PersonsWith(person);
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset).ProcessAsync(Request("admin@test.local"));

        // Then
        Assert.Same(person, passwordReset.Recipient);
    }

    [UnitFact]
    public async Task GivenUnknownEmail_WhenProcessingRecovery_ThenNoTokenIsIssued()
    {
        // Given — AF-12a: the address belongs to nobody
        var persons = await PersonsWith(Person(10, "admin@test.local", Roles.SystemAdmin));
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset).ProcessAsync(Request("nobody@test.local"));

        // Then — nothing issued
        Assert.Null(passwordReset.Recipient);
    }

    [UnitFact]
    public async Task GivenUserOfAnotherScope_WhenProcessingRecovery_ThenNoTokenIsIssued()
    {
        // Given — AF-12a: the email exists, but as a User of a different scope. Two Users may share
        // an email across scopes, so the scope is part of the identity being recovered.
        var theirScope = Scope(1);
        var otherScope = Scope(2);
        var persons = await PersonsWith(User(10, "user@test.local", theirScope));
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset)
            .ProcessAsync(Request("user@test.local", otherScope.PublicId));

        // Then
        Assert.Null(passwordReset.Recipient);
    }

    [UnitFact]
    public async Task GivenUserEmailWithoutScopeId_WhenProcessingRecovery_ThenNoTokenIsIssued()
    {
        // Given — AF-12a: without a scope id the admin lookup runs, which must not reach a User
        var persons = await PersonsWith(User(10, "user@test.local", Scope(1)));
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset).ProcessAsync(Request("user@test.local"));

        // Then
        Assert.Null(passwordReset.Recipient);
    }

    [UnitFact]
    public async Task GivenLogicallyDeletedPerson_WhenProcessingRecovery_ThenNoTokenIsIssued()
    {
        // Given a deleted account. UC-11 refuses to authenticate it (AF-11c), so a reset link would
        // produce a password that cannot be used — and saying so would confirm the account exists.
        var persons = await PersonsWith(
            Person(10, "admin@test.local", Roles.SystemAdmin, isDeleted: true));
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset).ProcessAsync(Request("admin@test.local"));

        // Then
        Assert.Null(passwordReset.Recipient);
    }

    [UnitFact]
    public async Task GivenUserWhoseScopeIsDeleted_WhenProcessingRecovery_ThenNoTokenIsIssued()
    {
        // Given a live User of a deleted scope — refused at login by AF-11d
        var scope = Scope(1, isDeleted: true);
        var persons = await PersonsWith(User(10, "user@test.local", scope));
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset)
            .ProcessAsync(Request("user@test.local", scope.PublicId));

        // Then
        Assert.Null(passwordReset.Recipient);
    }

    [UnitFact]
    public async Task GivenScopeAdminWhoseScopesAreAllDeleted_WhenProcessingRecovery_ThenNoTokenIsIssued()
    {
        // Given a ScopeAdmin with nothing left to administer — refused at login by AF-11e
        var persons = await PersonsWith(ScopeAdmin(
            10, "admin@test.local", Scope(1, isDeleted: true), Scope(2, isDeleted: true)));
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset).ProcessAsync(Request("admin@test.local"));

        // Then
        Assert.Null(passwordReset.Recipient);
    }

    [UnitFact]
    public async Task GivenScopeAdminWithOneLiveScope_WhenProcessingRecovery_ThenTokenIsIssuedForThem()
    {
        // Given the boundary of the rule above: one owned scope deleted, one still live
        var person = ScopeAdmin(10, "admin@test.local", Scope(1, isDeleted: true), Scope(2));
        var persons = await PersonsWith(person);
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset).ProcessAsync(Request("admin@test.local"));

        // Then
        Assert.Same(person, passwordReset.Recipient);
    }

    [UnitFact]
    public async Task GivenARestrictedPerson_WhenProcessingRecovery_ThenNoTokenIsIssued()
    {
        // Given — NFR-24: mailing a restricted identity would be processing it
        var person = Person(10, "admin@test.local", Roles.SystemAdmin);
        person.ProcessingRestrictedAt = DateTime.UtcNow.AddDays(-1);
        var persons = await PersonsWith(person);
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset).ProcessAsync(Request("admin@test.local"));

        // Then
        Assert.Null(passwordReset.Recipient);
    }

    [UnitFact]
    public async Task GivenAResetLinkIssuedInsideTheCooldown_WhenProcessingRecovery_ThenNoneIsIssued()
    {
        // Given a link issued a minute ago — by an earlier request, or by UC-52
        var person = ScopeAdmin(10, "admin@test.local", Scope(1));
        var persons = await PersonsWith(person);
        var tokens = await TokensIssuedAsync(person, TimeSpan.FromMinutes(1));
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset, tokens).ProcessAsync(Request("admin@test.local"));

        // Then — skipped silently: the caller was answered long ago, and the link already sent works
        Assert.Null(passwordReset.Recipient);
    }

    [UnitFact]
    public async Task GivenTheLastResetLinkWasIssuedBeforeTheCooldown_WhenProcessingRecovery_ThenANewOneIsIssued()
    {
        // Given
        var person = ScopeAdmin(10, "admin@test.local", Scope(1));
        var persons = await PersonsWith(person);
        var tokens = await TokensIssuedAsync(person, TimeSpan.FromMinutes(6));
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset, tokens).ProcessAsync(Request("admin@test.local"));

        // Then
        Assert.Same(person, passwordReset.Recipient);
    }

    [UnitFact]
    public async Task GivenAnotherPersonsResetLinkIssuedInsideTheCooldown_WhenProcessingRecovery_ThenOneIsIssued()
    {
        // Given — the cooldown is per person
        var person = ScopeAdmin(10, "admin@test.local", Scope(1));
        var other = ScopeAdmin(11, "other@test.local", Scope(2));
        var persons = await PersonsWith(person, other);
        var tokens = await TokensIssuedAsync(other, TimeSpan.FromMinutes(1));
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset, tokens).ProcessAsync(Request("admin@test.local"));

        // Then
        Assert.Same(person, passwordReset.Recipient);
    }

    [UnitFact]
    public async Task GivenACooldownLongerThanTheLinkLifetime_WhenTheLastLinkHasExpired_ThenANewOneIsIssued()
    {
        // Given a two-hour cooldown and a one-hour link issued 61 minutes ago — dead, so holding the
        // cooldown to its full length would leave the owner with no working link at all
        var person = ScopeAdmin(10, "admin@test.local", Scope(1));
        var persons = await PersonsWith(person);
        var tokens = await TokensIssuedAsync(person, TimeSpan.FromMinutes(61));
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset, tokens, TimeSpan.FromHours(2))
            .ProcessAsync(Request("admin@test.local"));

        // Then — the cooldown is clamped to the link's lifetime
        Assert.Same(person, passwordReset.Recipient);
    }

    // FR-PR-09: with scopeAdmin, the request names a Scope Admin who owns the scope, never the scope's
    // User of the same address, and the link goes out through that scope. Every other combination is
    // AF-12a: nothing issued, so nothing is learned about who owns a scope.

    [UnitFact]
    public async Task GivenAnOwnerOfTheScope_WhenRecoveringAsScopeAdmin_ThenTheLinkIsIssuedThroughThatScope()
    {
        // Given
        var scope = Scope(1);
        var person = ScopeAdmin(10, "owner@test.local", Scope(2), scope);
        var persons = await PersonsWith(person);
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset).ProcessAsync(ScopeAdminRequest("owner@test.local", scope.PublicId));

        // Then
        Assert.Same(person, passwordReset.Recipient);
        Assert.Equal(scope.Id, passwordReset.OwnedScopeId);
    }

    [UnitFact]
    public async Task GivenAnAddressHeldByAUserOfTheScopeAndItsOwner_WhenRecoveringAsScopeAdmin_ThenTheOwnerIsChosen()
    {
        // Given the same address as a User of the scope and as the Scope Admin who owns it
        var scope = Scope(1);
        var user = User(10, "both@test.local", scope);
        var owner = ScopeAdmin(11, "both@test.local", scope);
        var persons = await PersonsWith(user, owner);
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset).ProcessAsync(ScopeAdminRequest("both@test.local", scope.PublicId));

        // Then
        Assert.Same(owner, passwordReset.Recipient);
        Assert.Equal(scope.Id, passwordReset.OwnedScopeId);
    }

    [UnitFact]
    public async Task GivenAnAddressHeldByAUserOfTheScopeAndItsOwner_WhenRecoveringWithoutTheFlag_ThenTheUserIsChosen()
    {
        // Given — without the flag, a scope id still means a User, exactly as before
        var scope = Scope(1);
        var user = User(10, "both@test.local", scope);
        var owner = ScopeAdmin(11, "both@test.local", scope);
        var persons = await PersonsWith(user, owner);
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset).ProcessAsync(Request("both@test.local", scope.PublicId));

        // Then
        Assert.Same(user, passwordReset.Recipient);
        Assert.Null(passwordReset.OwnedScopeId);
    }

    [UnitFact]
    public async Task GivenAScopeAdminRecoveringWithoutTheFlag_WhenProcessingRecovery_ThenNoScopeIsNamed()
    {
        // Given
        var person = ScopeAdmin(10, "owner@test.local", Scope(1));
        var persons = await PersonsWith(person);
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset).ProcessAsync(Request("owner@test.local"));

        // Then — Heimdall's own link and sender, as before
        Assert.Same(person, passwordReset.Recipient);
        Assert.Null(passwordReset.OwnedScopeId);
    }

    [UnitFact]
    public async Task GivenTheFlagWithoutAScopeId_WhenProcessingRecovery_ThenNoTokenIsIssued()
    {
        // Given
        var persons = await PersonsWith(ScopeAdmin(10, "owner@test.local", Scope(1)));
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset).ProcessAsync(ScopeAdminRequest("owner@test.local", null));

        // Then
        Assert.Null(passwordReset.Recipient);
    }

    [UnitFact]
    public async Task GivenAScopeAdminWhoDoesNotOwnTheScope_WhenRecoveringAsScopeAdmin_ThenNoTokenIsIssued()
    {
        // Given a Scope Admin of another scope
        var named = Scope(1);
        var persons = await PersonsWith(ScopeAdmin(10, "owner@test.local", Scope(2)));
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset).ProcessAsync(ScopeAdminRequest("owner@test.local", named.PublicId));

        // Then
        Assert.Null(passwordReset.Recipient);
    }

    [UnitFact]
    public async Task GivenAnOwnerOfADeletedScope_WhenRecoveringAsScopeAdmin_ThenNoTokenIsIssued()
    {
        // Given an owner who can still sign in through another scope, naming the deleted one
        var deleted = Scope(1, isDeleted: true);
        var persons = await PersonsWith(ScopeAdmin(10, "owner@test.local", deleted, Scope(2)));
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset).ProcessAsync(ScopeAdminRequest("owner@test.local", deleted.PublicId));

        // Then
        Assert.Null(passwordReset.Recipient);
    }

    [UnitFact]
    public async Task GivenASystemAdminOwningTheScope_WhenRecoveringAsScopeAdmin_ThenNoTokenIsIssued()
    {
        // Given — a System Admin's link never goes through a scope's page, even one they own
        var scope = Scope(1);
        var systemAdmin = Person(10, "root@test.local", Roles.SystemAdmin);
        systemAdmin.ScopeOwnerships = [new ScopeOwner { ScopeId = scope.Id, Scope = scope }];
        var persons = await PersonsWith(systemAdmin);
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset).ProcessAsync(ScopeAdminRequest("root@test.local", scope.PublicId));

        // Then
        Assert.Null(passwordReset.Recipient);
    }

    [UnitFact]
    public async Task GivenOnlyAUserOfTheScope_WhenRecoveringAsScopeAdmin_ThenNoTokenIsIssued()
    {
        // Given
        var scope = Scope(1);
        var persons = await PersonsWith(User(10, "user@test.local", scope));
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset).ProcessAsync(ScopeAdminRequest("user@test.local", scope.PublicId));

        // Then
        Assert.Null(passwordReset.Recipient);
    }

    [UnitFact]
    public async Task GivenARestrictedOwner_WhenRecoveringAsScopeAdmin_ThenNoTokenIsIssued()
    {
        // Given
        var scope = Scope(1);
        var owner = ScopeAdmin(10, "owner@test.local", scope);
        owner.ProcessingRestrictedAt = DateTime.UtcNow.AddDays(-1);
        var persons = await PersonsWith(owner);
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset).ProcessAsync(ScopeAdminRequest("owner@test.local", scope.PublicId));

        // Then
        Assert.Null(passwordReset.Recipient);
    }

    [UnitFact]
    public async Task GivenALinkIssuedToTheOwnerInsideTheCooldown_WhenRecoveringAsScopeAdmin_ThenNoneIsIssued()
    {
        // Given — the cooldown is the person's, with the flag or without
        var scope = Scope(1);
        var owner = ScopeAdmin(10, "owner@test.local", scope);
        var persons = await PersonsWith(owner);
        var tokens = await TokensIssuedAsync(owner, TimeSpan.FromMinutes(1));
        var passwordReset = new RecordingResetService();

        // When
        await ProcessorFor(persons, passwordReset, tokens)
            .ProcessAsync(ScopeAdminRequest("owner@test.local", scope.PublicId));

        // Then
        Assert.Null(passwordReset.Recipient);
    }

    // #394: a link whose token was not stored is not mailed by the service. The caller was answered before the
    // lookup, so the worker's log line is the only trace, and it names no address (NFR-22).

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenTheLinksTokenCouldNotBeStored_WhenProcessingRecovery_ThenTheFailureIsLoggedWithoutTheAddress(
        bool scopeAdmin)
    {
        // Given
        var scope = Scope(1);
        var person = scopeAdmin ? ScopeAdmin(10, "owner@test.local", scope) : User(10, "owner@test.local", scope);
        var persons = await PersonsWith(person);
        var passwordReset = new RecordingResetService { Result = new LinkIssueResult([RelationalErrors.TransientMessage]) };
        var logger = new RecordingLogger<PasswordRecoveryProcessor>();
        var processor = new PasswordRecoveryProcessor(
            persons, new AsyncFakeRepository<PasswordResetToken, long>(), passwordReset, s_resetOptions,
            new AdminEmailOptions { Cooldown = TimeSpan.FromMinutes(5) }, logger);

        // When
        await processor.ProcessAsync(scopeAdmin
            ? ScopeAdminRequest("owner@test.local", scope.PublicId)
            : Request("owner@test.local", scope.PublicId));

        // Then
        Assert.Same(person, passwordReset.Recipient);
        var (level, text) = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, level);
        Assert.Contains("could not be stored", text);
        Assert.Contains(RelationalErrors.TransientMessage, text);
        Assert.DoesNotContain("owner@test.local", text);
    }

    [UnitFact]
    public async Task GivenTheLinkWasSent_WhenProcessingRecovery_ThenNoFailureIsLogged()
    {
        // Given
        var scope = Scope(1);
        var persons = await PersonsWith(User(10, "user@test.local", scope));
        var logger = new RecordingLogger<PasswordRecoveryProcessor>();
        var processor = new PasswordRecoveryProcessor(
            persons, new AsyncFakeRepository<PasswordResetToken, long>(), new RecordingResetService(), s_resetOptions,
            new AdminEmailOptions { Cooldown = TimeSpan.FromMinutes(5) }, logger);

        // When
        await processor.ProcessAsync(Request("user@test.local", scope.PublicId));

        // Then
        Assert.DoesNotContain(logger.Entries, entry => entry.Level >= LogLevel.Warning);
    }
}
