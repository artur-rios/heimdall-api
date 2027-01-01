using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Email;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using Moq;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for PasswordResetService (UC-12 steps 3 and 4, FR-PR-02): a token is persisted for the
// person, unused and with a future expiry, then handed to the sender.
//
// Since TH-14 the token itself is not persisted — only its SHA-256 — so every property of the token
// is now asserted against what the *sender* was handed, which is the only place the plaintext exists
// after issue. That is also how a caller obtains it: out of an email. A test that read it back from
// the repository would be testing a system where the fix had not been made.
public class PasswordResetServiceTests
{
    private static async Task<Person> PersonAsync()
    {
        var person = new Person { Email = "user@test.local" };

        await new AsyncFakeRepository<Person, long>().CreateAsync(person); // assigns person.Id

        return person;
    }

    /// <summary>
    ///     A sender that records every token it is asked to deliver, in order.
    /// </summary>
    private static Mock<IPasswordResetSender> RecordingSender(List<string> delivered)
    {
        var sender = new Mock<IPasswordResetSender>();

        sender.Setup(s => s.SendAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<EmailSender?>()))
            .Callback<string, string, string?, EmailSender?>((_, token, _, _) => delivered.Add(token))
            .Returns(Task.CompletedTask);

        return sender;
    }

    [UnitFact]
    public async Task GivenAPerson_WhenIssuingAndSending_ThenTokenIsPersistedAndSent()
    {
        // Given
        var delivered = new List<string>();
        var tokens = new AsyncFakeRepository<PasswordResetToken, long>();
        var sender = RecordingSender(delivered);
        var options = new PasswordResetOptions { TokenLifetime = TimeSpan.FromHours(1) };
        var service = new PasswordResetService(tokens, new AsyncFakeRepository<Scope, long>(), sender.Object, options);
        var person = await PersonAsync();

        // When
        await service.IssueAndSendAsync(person);

        // Then — a token was stored for the person, unused, expiring in the future
        var stored = (await tokens.GetAllAsync()).Data!.Single();
        Assert.Equal(person.Id, stored.PersonId);
        Assert.False(stored.Used);
        Assert.NotEmpty(stored.TokenHash);
        Assert.True(stored.ExpiresAt > DateTime.UtcNow);

        // Then — the sender received the person's email and the token whose digest was stored
        var sent = Assert.Single(delivered);
        sender.Verify(s => s.SendAsync(person.Email, sent, null, It.IsAny<EmailSender?>()), Times.Once);
        Assert.Equal(SingleUseTokenHash.Of(sent), stored.TokenHash);
    }

    [UnitFact]
    public async Task GivenAPerson_WhenIssuingAndSending_ThenTheTokenItselfIsNotStored()
    {
        // TH-14, stated as an assertion rather than as a comment. What was stored has to be the
        // digest and nothing else: a row that also kept the token, in any column, would let anyone
        // who can read the table complete a reset for the account.
        var delivered = new List<string>();
        var tokens = new AsyncFakeRepository<PasswordResetToken, long>();
        var service = new PasswordResetService(
            tokens, new AsyncFakeRepository<Scope, long>(), RecordingSender(delivered).Object,
            new PasswordResetOptions());

        await service.IssueAndSendAsync(await PersonAsync());

        var stored = (await tokens.GetAllAsync()).Data!.Single();
        var sent = Assert.Single(delivered);

        Assert.Equal(SingleUseTokenHash.Of(sent), stored.TokenHash);
        Assert.NotEqual(sent, stored.TokenHash);
    }

    [UnitFact]
    public async Task GivenAConfiguredLifetime_WhenIssuingAndSending_ThenExpiryHonoursIt()
    {
        // Given a lifetime far from the one-hour default, so the assertion cannot pass by accident
        var tokens = new AsyncFakeRepository<PasswordResetToken, long>();
        var options = new PasswordResetOptions { TokenLifetime = TimeSpan.FromMinutes(15) };
        var service = new PasswordResetService(
            tokens, new AsyncFakeRepository<Scope, long>(), new Mock<IPasswordResetSender>().Object, options);
        var issuedAt = DateTime.UtcNow;

        // When
        await service.IssueAndSendAsync(await PersonAsync());

        // Then — expiry lands a quarter-hour out, allowing for the clock moving during the call
        var stored = (await tokens.GetAllAsync()).Data!.Single();
        Assert.InRange(
            stored.ExpiresAt,
            issuedAt.AddMinutes(15),
            issuedAt.AddMinutes(15).AddSeconds(30));
    }

    [UnitFact]
    public async Task GivenTwoRequests_WhenIssuingAndSending_ThenTokensDiffer()
    {
        // Given a service issuing twice for the same person: the token is what stands between an
        // intercepted mailbox and a changed password, so it must not be predictable from a prior one
        var delivered = new List<string>();
        var tokens = new AsyncFakeRepository<PasswordResetToken, long>();
        var service = new PasswordResetService(
            tokens, new AsyncFakeRepository<Scope, long>(), RecordingSender(delivered).Object,
            new PasswordResetOptions());
        var person = await PersonAsync();

        // When
        await service.IssueAndSendAsync(person);
        await service.IssueAndSendAsync(person);

        // Then
        var stored = (await tokens.GetAllAsync()).Data!.ToList();
        Assert.Equal(2, stored.Count);
        Assert.Equal(2, delivered.Count);
        Assert.NotEqual(delivered[0], delivered[1]);

        // And the digests differ with them, which is what the unique index relies on.
        Assert.NotEqual(stored[0].TokenHash, stored[1].TokenHash);
    }

    [UnitFact]
    public async Task GivenAPerson_WhenIssuingAndSending_ThenTokenIsLongAndUrlSafe()
    {
        // Given / When — the token's secrecy rests on its length, and it travels inside a link in
        // an email, so it must survive a URL
        var delivered = new List<string>();
        var tokens = new AsyncFakeRepository<PasswordResetToken, long>();
        var service = new PasswordResetService(
            tokens, new AsyncFakeRepository<Scope, long>(), RecordingSender(delivered).Object,
            new PasswordResetOptions());

        await service.IssueAndSendAsync(await PersonAsync());

        // Then
        var token = Assert.Single(delivered);
        Assert.Equal(48, token.Length);

        // The service asks CustomRandom for letters and digits. Before ArturRios.Util 1.5.0 that
        // request was only half honoured — the helper padded from its full alphabet — so this
        // assertion is what proves the fixed version is the one being resolved. Escaping in the
        // sender means nothing breaks if it ever regresses, but a regression should be caught here
        // rather than tolerated.
        Assert.All(token, character => Assert.True(
            char.IsAsciiLetterOrDigit(character),
            $"token contains the non-alphanumeric character '{character}'"));
    }

    private static async Task<(PasswordResetService service, Mock<IPasswordResetSender> sender)> ServiceAsync(
        params Scope[] seeded)
    {
        var scopes = new AsyncFakeRepository<Scope, long>();

        foreach (var scope in seeded)
        {
            await scopes.CreateAsync(scope);
        }

        var sender = new Mock<IPasswordResetSender>();
        var service = new PasswordResetService(
            new AsyncFakeRepository<PasswordResetToken, long>(), scopes, sender.Object, new PasswordResetOptions());

        return (service, sender);
    }

    [UnitFact]
    public async Task GivenAPersonInAScopeWithALink_WhenIssuingAndSending_ThenTheSenderGetsThatScopesLinkBase()
    {
        // Another scope's link sits beside it: the person's own scope is the one that must be read
        var other = new Scope { Name = "Other", PasswordResetUrl = "https://other.test/reset" };
        var scope = new Scope
        {
            Name = "Fortuna",
            PasswordResetUrl = "https://fortuna.test/password-reset",
            EmailVerificationUrl = "https://fortuna.test/verify-email"
        };
        var (service, sender) = await ServiceAsync(other, scope);

        await service.IssueAndSendAsync(new Person { Email = "user@test.local", ScopeId = scope.Id });

        // The reset link, not the verification one, is what a reset email takes
        sender.Verify(
            s => s.SendAsync("user@test.local", It.IsAny<string>(), "https://fortuna.test/password-reset", It.IsAny<EmailSender?>()),
            Times.Once);
    }

    [UnitFact]
    public async Task GivenAPersonInAScopeWithNoLink_WhenIssuingAndSending_ThenTheLinkBaseIsNull()
    {
        var scope = new Scope { Name = "Fortuna", EmailVerificationUrl = "https://fortuna.test/verify-email" };
        var (service, sender) = await ServiceAsync(scope);

        await service.IssueAndSendAsync(new Person { Email = "user@test.local", ScopeId = scope.Id });

        sender.Verify(s => s.SendAsync("user@test.local", It.IsAny<string>(), null, It.IsAny<EmailSender?>()), Times.Once);
    }

    [UnitFact]
    public async Task GivenAnAdminWithNoScope_WhenIssuingAndSending_ThenTheLinkBaseIsNullSoTheGlobalLinkApplies()
    {
        // A scope with a link exists, and the admin must not pick it up: admins have no scope
        var (service, sender) = await ServiceAsync(
            new Scope { Name = "Fortuna", PasswordResetUrl = "https://fortuna.test/password-reset" });

        await service.IssueAndSendAsync(new Person { Email = "admin@test.local", ScopeId = null });

        sender.Verify(s => s.SendAsync("admin@test.local", It.IsAny<string>(), null, It.IsAny<EmailSender?>()), Times.Once);
    }

    [UnitFact]
    public async Task GivenAUserOfAScopeWithASender_WhenResettingThePassword_ThenTheEmailCarriesTheScopeSender()
    {
        // Given
        var other = new Scope { Name = "Other", EmailSenderAddress = "other@mg.example.com" };
        var scope = new Scope
        {
            PublicId = Guid.NewGuid(),
            Name = "Moneta",
            EmailSenderAddress = "moneta@mg.example.com",
            EmailSenderName = "Moneta"
        };
        var (service, sender) = await ServiceAsync(other, scope);

        // When
        await service.IssueAndSendAsync(new Person { Email = "user@test.local", ScopeId = scope.Id });

        // Then
        sender.Verify(s => s.SendAsync("user@test.local", It.IsAny<string>(), It.IsAny<string?>(),
            new EmailSender("moneta@mg.example.com", "Moneta", scope.PublicId)), Times.Once);
    }

    [UnitFact]
    public async Task GivenAScopeAdmin_WhenResettingThePassword_ThenTheEmailHasNoSender()
    {
        // Given
        var (service, sender) = await ServiceAsync(
            new Scope { Name = "Moneta", EmailSenderAddress = "moneta@mg.example.com", EmailSenderName = "Moneta" });

        // When
        await service.IssueAndSendAsync(new Person { Email = "admin@test.local", ScopeId = null });

        // Then
        sender.Verify(s => s.SendAsync("admin@test.local", It.IsAny<string>(), null, null), Times.Once);
    }

    // FR-PR-09: a Scope Admin's own recovery through a scope they own. The sender is the scope's, which only a
    // System Admin sets (FR-SR-16); the link is the scope's only while the admin is its one live owner, since
    // any owner may set it and a co-owner's page must never receive another owner's token (TH-72).

    private static Person Admin(long id, bool isDeleted = false) =>
        new() { Id = id, Email = $"admin-{id}@test.local", IsDeleted = isDeleted };

    private static Scope OwnedScope(params Person[] owners)
    {
        var scope = new Scope
        {
            PublicId = Guid.NewGuid(),
            Name = "Mosaic",
            PasswordResetUrl = "https://mosaic.test/reset-password",
            EmailVerificationUrl = "https://mosaic.test/verify-email",
            EmailSenderAddress = "mosaic@mg.example.com",
            EmailSenderName = "Mosaic"
        };

        foreach (var owner in owners)
        {
            scope.Owners.Add(new ScopeOwner { PersonId = owner.Id, Person = owner, Scope = scope });
        }

        return scope;
    }

    [UnitFact]
    public async Task GivenTheScopesSoleOwner_WhenIssuingForTheOwnedScope_ThenTheEmailTakesTheScopesLinkAndSender()
    {
        // Given another scope beside it, whose settings must not be read
        var admin = Admin(10);
        var other = new Scope { Name = "Other", PasswordResetUrl = "https://other.test/reset", EmailSenderAddress = "other@mg.example.com" };
        var scope = OwnedScope(admin);
        var (service, sender) = await ServiceAsync(other, scope);

        // When
        await service.IssueAndSendForOwnedScopeAsync(admin, scope.Id);

        // Then
        sender.Verify(s => s.SendAsync(admin.Email, It.IsAny<string>(), "https://mosaic.test/reset-password",
            new EmailSender("mosaic@mg.example.com", "Mosaic", scope.PublicId)), Times.Once);
    }

    [UnitFact]
    public async Task GivenACoOwnedScope_WhenIssuingForTheOwnedScope_ThenTheLinkIsTheGlobalOneAndTheSenderTheScopes()
    {
        // Given a scope with two live owners
        var admin = Admin(10);
        var coOwner = Admin(11);
        var scope = OwnedScope(admin, coOwner);
        var (service, sender) = await ServiceAsync(scope);

        // When
        await service.IssueAndSendForOwnedScopeAsync(admin, scope.Id);

        // Then — no link base, so Heimdall's own reset page; the scope's sender still
        sender.Verify(s => s.SendAsync(admin.Email, It.IsAny<string>(), null,
            new EmailSender("mosaic@mg.example.com", "Mosaic", scope.PublicId)), Times.Once);
    }

    [UnitFact]
    public async Task GivenACoOwnerWhoIsLogicallyDeleted_WhenIssuingForTheOwnedScope_ThenTheAdminIsTheSoleLiveOwner()
    {
        // Given — a deleted owner cannot sign in, so cannot set the link any more
        var admin = Admin(10);
        var scope = OwnedScope(admin, Admin(11, isDeleted: true));
        var (service, sender) = await ServiceAsync(scope);

        // When
        await service.IssueAndSendForOwnedScopeAsync(admin, scope.Id);

        // Then
        sender.Verify(s => s.SendAsync(admin.Email, It.IsAny<string>(), "https://mosaic.test/reset-password",
            It.IsAny<EmailSender?>()), Times.Once);
    }

    [UnitFact]
    public async Task GivenAScopeTheAdminDoesNotOwn_WhenIssuingForIt_ThenTheLinkIsTheGlobalOne()
    {
        // Given a scope whose one live owner is someone else
        var admin = Admin(10);
        var scope = OwnedScope(Admin(11));
        var (service, sender) = await ServiceAsync(scope);

        // When
        await service.IssueAndSendForOwnedScopeAsync(admin, scope.Id);

        // Then
        sender.Verify(s => s.SendAsync(admin.Email, It.IsAny<string>(), null, It.IsAny<EmailSender?>()), Times.Once);
    }

    [UnitFact]
    public async Task GivenTheScopesSoleOwner_WhenIssuingForTheOwnedScope_ThenTheTokenIsStoredForTheAdmin()
    {
        // Given
        var admin = Admin(10);
        var scope = OwnedScope(admin);
        var scopes = new AsyncFakeRepository<Scope, long>();
        await scopes.CreateAsync(scope);
        var tokens = new AsyncFakeRepository<PasswordResetToken, long>();
        var delivered = new List<string>();
        var service = new PasswordResetService(tokens, scopes, RecordingSender(delivered).Object, new PasswordResetOptions());

        // When
        await service.IssueAndSendForOwnedScopeAsync(admin, scope.Id);

        // Then
        var stored = (await tokens.GetAllAsync()).Data!.Single();
        Assert.Equal(admin.Id, stored.PersonId);
        Assert.Equal(SingleUseTokenHash.Of(Assert.Single(delivered)), stored.TokenHash);
    }

    // #394: a token the database did not store is never mailed, and the write's errors are the caller's to answer.

    [UnitFact]
    public async Task GivenTheTokensInsertFails_WhenIssuingAndSending_ThenNothingIsSentAndTheErrorsAreReturned()
    {
        // Given
        var delivered = new List<string>();
        var tokens = new ScriptedRepository<PasswordResetToken, long>(new AsyncFakeRepository<PasswordResetToken, long>())
        {
            CreateError = RelationalErrors.TransientMessage
        };
        var service = new PasswordResetService(
            tokens, new AsyncFakeRepository<Scope, long>(), RecordingSender(delivered).Object, new PasswordResetOptions());

        // When
        var link = await service.IssueAndSendAsync(await PersonAsync());

        // Then
        Assert.True(link.Failed);
        Assert.Equal([RelationalErrors.TransientMessage], link.Errors);
        Assert.Empty(delivered);
    }

    [UnitFact]
    public async Task GivenTheTokensInsertFails_WhenIssuingForTheOwnedScope_ThenNothingIsSentAndTheErrorsAreReturned()
    {
        // Given
        var admin = Admin(10);
        var scope = OwnedScope(admin);
        var scopes = new AsyncFakeRepository<Scope, long>();
        await scopes.CreateAsync(scope);
        var delivered = new List<string>();
        var tokens = new ScriptedRepository<PasswordResetToken, long>(new AsyncFakeRepository<PasswordResetToken, long>())
        {
            CreateError = RelationalErrors.TransientMessage
        };
        var service = new PasswordResetService(tokens, scopes, RecordingSender(delivered).Object, new PasswordResetOptions());

        // When
        var link = await service.IssueAndSendForOwnedScopeAsync(admin, scope.Id);

        // Then
        Assert.True(link.Failed);
        Assert.Equal([RelationalErrors.TransientMessage], link.Errors);
        Assert.Empty(delivered);
    }

    [UnitFact]
    public async Task GivenAPerson_WhenIssuingAndSending_ThenTheLinkIsReportedSent()
    {
        // Given
        var service = new PasswordResetService(
            new AsyncFakeRepository<PasswordResetToken, long>(), new AsyncFakeRepository<Scope, long>(),
            RecordingSender([]).Object, new PasswordResetOptions());

        // When
        var link = await service.IssueAndSendAsync(await PersonAsync());

        // Then
        Assert.False(link.Failed);
        Assert.Empty(link.Errors);
    }
}
