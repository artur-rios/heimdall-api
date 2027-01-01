using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Email;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using Moq;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for EmailVerificationService (UC-06, FR-EV-01/02): a token is persisted for the person
// with a future expiry and Used=false, then handed to the sender.
//
// As in PasswordResetServiceTests, the token's own properties are asserted against what the sender
// was handed rather than against the stored row: since TH-14 the row keeps only a SHA-256, and the
// plaintext exists nowhere else once the method returns.
public class EmailVerificationServiceTests
{
    [UnitFact]
    public async Task GivenAPerson_WhenIssuingAndSending_ThenTokenIsPersistedAndSent()
    {
        // Given
        var delivered = new List<string>();
        var tokens = new AsyncFakeRepository<EmailVerificationToken, long>();
        var sender = new Mock<IEmailVerificationSender>();

        sender.Setup(s => s.SendAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<EmailSender?>()))
            .Callback<string, string, string?, EmailSender?>((_, token, _, _) => delivered.Add(token))
            .Returns(Task.CompletedTask);

        var options = new EmailVerificationOptions { TokenLifetime = TimeSpan.FromHours(1) };
        var service = new EmailVerificationService(tokens, new AsyncFakeRepository<Scope, long>(), sender.Object, options);
        var person = new Person { Email = "user@test.local" };
        await new AsyncFakeRepository<Person, long>().CreateAsync(person); // assigns person.Id

        // When
        await service.IssueAndSendAsync(person);

        // Then — a token was stored for the person, unused, expiring in the future
        var stored = (await tokens.GetAllAsync()).Data!.Single();
        Assert.Equal(person.Id, stored.PersonId);
        Assert.False(stored.Used);
        Assert.NotEmpty(stored.TokenHash);
        Assert.True(stored.ExpiresAt > DateTime.UtcNow);

        // Then — alphanumeric, so it survives the link it is delivered in. Same request and same
        // guarantee as PasswordResetService, and only honoured from ArturRios.Util 1.5.0 onwards.
        var sent = Assert.Single(delivered);

        Assert.All(sent, character => Assert.True(
            char.IsAsciiLetterOrDigit(character),
            $"token contains the non-alphanumeric character '{character}'"));

        // Then — the sender received the person's email, and what was stored is that token's digest
        // rather than the token (TH-14)
        sender.Verify(s => s.SendAsync(person.Email, sent, null, It.IsAny<EmailSender?>()), Times.Once);
        Assert.Equal(SingleUseTokenHash.Of(sent), stored.TokenHash);
    }

    private static async Task<(EmailVerificationService service, Mock<IEmailVerificationSender> sender)> ServiceAsync(
        params Scope[] seeded)
    {
        var scopes = new AsyncFakeRepository<Scope, long>();

        foreach (var scope in seeded)
        {
            await scopes.CreateAsync(scope);
        }

        var sender = new Mock<IEmailVerificationSender>();
        var service = new EmailVerificationService(
            new AsyncFakeRepository<EmailVerificationToken, long>(), scopes, sender.Object,
            new EmailVerificationOptions());

        return (service, sender);
    }

    [UnitFact]
    public async Task GivenAPersonInAScopeWithALink_WhenIssuingAndSending_ThenTheSenderGetsThatScopesLinkBase()
    {
        // Another scope's link sits beside it: the person's own scope is the one that must be read
        var other = new Scope { Name = "Other", EmailVerificationUrl = "https://other.test/verify" };
        var scope = new Scope { Name = "Fortuna", EmailVerificationUrl = "https://fortuna.test/verify-email" };
        var (service, sender) = await ServiceAsync(other, scope);
        var person = new Person { Email = "user@test.local", ScopeId = scope.Id };

        await service.IssueAndSendAsync(person);

        sender.Verify(
            s => s.SendAsync("user@test.local", It.IsAny<string>(), "https://fortuna.test/verify-email", It.IsAny<EmailSender?>()),
            Times.Once);
    }

    [UnitFact]
    public async Task GivenAPersonInAScopeWithNoLink_WhenIssuingAndSending_ThenTheLinkBaseIsNull()
    {
        var scope = new Scope { Name = "Fortuna" };
        var (service, sender) = await ServiceAsync(scope);

        await service.IssueAndSendAsync(new Person { Email = "user@test.local", ScopeId = scope.Id });

        sender.Verify(s => s.SendAsync("user@test.local", It.IsAny<string>(), null, It.IsAny<EmailSender?>()), Times.Once);
    }

    [UnitFact]
    public async Task GivenAnAdminWithNoScope_WhenIssuingAndSending_ThenTheLinkBaseIsNullSoTheGlobalLinkApplies()
    {
        // A scope with a link exists, and the admin must not pick it up: admins have no scope
        var (service, sender) = await ServiceAsync(
            new Scope { Name = "Fortuna", EmailVerificationUrl = "https://fortuna.test/verify-email" });

        await service.IssueAndSendAsync(new Person { Email = "admin@test.local", ScopeId = null });

        sender.Verify(s => s.SendAsync("admin@test.local", It.IsAny<string>(), null, It.IsAny<EmailSender?>()), Times.Once);
    }

    [UnitFact]
    public async Task GivenAUserOfAScopeWithASender_WhenVerifying_ThenTheEmailCarriesTheScopeSender()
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
    public async Task GivenAScopeAdmin_WhenVerifying_ThenTheEmailHasNoSender()
    {
        // Given
        var (service, sender) = await ServiceAsync(
            new Scope { Name = "Moneta", EmailSenderAddress = "moneta@mg.example.com", EmailSenderName = "Moneta" });

        // When
        await service.IssueAndSendAsync(new Person { Email = "admin@test.local", ScopeId = null });

        // Then
        sender.Verify(s => s.SendAsync("admin@test.local", It.IsAny<string>(), null, null), Times.Once);
    }

    // #394: a token the database did not store is never mailed, and the write's errors are the caller's to answer.

    [UnitFact]
    public async Task GivenTheTokensInsertFails_WhenIssuingAndSending_ThenNothingIsSentAndTheErrorsAreReturned()
    {
        // Given
        var tokens = new ScriptedRepository<EmailVerificationToken, long>(new AsyncFakeRepository<EmailVerificationToken, long>())
        {
            CreateError = RelationalErrors.TransientMessage
        };
        var sender = new Mock<IEmailVerificationSender>();
        var service = new EmailVerificationService(
            tokens, new AsyncFakeRepository<Scope, long>(), sender.Object, new EmailVerificationOptions());

        // When
        var link = await service.IssueAndSendAsync(new Person { Email = "user@test.local" });

        // Then
        Assert.True(link.Failed);
        Assert.Equal([RelationalErrors.TransientMessage], link.Errors);
        sender.VerifyNoOtherCalls();
    }

    [UnitFact]
    public async Task GivenAPerson_WhenIssuingAndSending_ThenTheLinkIsReportedSent()
    {
        // Given
        var service = new EmailVerificationService(
            new AsyncFakeRepository<EmailVerificationToken, long>(), new AsyncFakeRepository<Scope, long>(),
            new Mock<IEmailVerificationSender>().Object, new EmailVerificationOptions());

        // When
        var link = await service.IssueAndSendAsync(new Person { Email = "user@test.local" });

        // Then
        Assert.False(link.Failed);
        Assert.Empty(link.Errors);
    }
}
