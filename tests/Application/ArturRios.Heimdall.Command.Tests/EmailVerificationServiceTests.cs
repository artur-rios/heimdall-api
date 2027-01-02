using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Email;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using Moq;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for EmailVerificationService (UC-06, FR-EV-01/02): a token is persisted for the person
// with a future expiry and Used=false, then handed to the sender. And for the replacement of a person's
// links (UC-15, UC-51; FR-EV-04, FR-EV-06): the live ones retired and the new token stored in one
// transaction, the link mailed once it is committed (#405).
//
// As in PasswordResetServiceTests, the token's own properties are asserted against what the sender
// was handed rather than against the stored row: since TH-14 the row keeps only a SHA-256, and the
// plaintext exists nowhere else once the method returns.
public class EmailVerificationServiceTests
{
    private static readonly DateTime s_now = DateTime.UtcNow;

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
        var service = new EmailVerificationService(
            tokens, new AsyncFakeRepository<Scope, long>(), sender.Object, options, InMemoryWriteTransactions.Instance,
            InMemoryAtomicWrites.Instance);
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
            new EmailVerificationOptions(), InMemoryWriteTransactions.Instance, InMemoryAtomicWrites.Instance);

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
            tokens, new AsyncFakeRepository<Scope, long>(), sender.Object, new EmailVerificationOptions(),
            InMemoryWriteTransactions.Instance, InMemoryAtomicWrites.Instance);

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
            new Mock<IEmailVerificationSender>().Object, new EmailVerificationOptions(),
            InMemoryWriteTransactions.Instance, InMemoryAtomicWrites.Instance);

        // When
        var link = await service.IssueAndSendAsync(new Person { Email = "user@test.local" });

        // Then
        Assert.False(link.Failed);
        Assert.Empty(link.Errors);
    }

    // The replacement of a person's links (UC-15 steps 3 to 5, UC-51 step 5): which links it retires and which
    // it leaves alone.

    private sealed record Replacement(
        AsyncFakeRepository<EmailVerificationToken, long> Stored,
        InMemoryWriteTransactions Transactions,
        Mock<IEmailVerificationSender> Sender,
        List<string> Delivered,
        Person Person)
    {
        /// <summary>The service over the stored links, or over <paramref name="tokens" /> when a test scripts their writes.</summary>
        public EmailVerificationService Service(
            IAsyncRepository<EmailVerificationToken, long>? tokens = null, IAtomicWrites? atomicWrites = null) => new(
            tokens ?? Stored, new AsyncFakeRepository<Scope, long>(), Sender.Object, new EmailVerificationOptions(),
            Transactions, atomicWrites ?? InMemoryAtomicWrites.Instance);

        public List<EmailVerificationToken> Links() => [.. Stored.Query().OrderBy(link => link.Id)];

        public async Task<EmailVerificationToken> LinkAsync(Person? person = null, DateTime? expiresAt = null)
        {
            var link = new EmailVerificationToken
            {
                PersonId = (person ?? Person).Id,
                TokenHash = SingleUseTokenHash.Of(Guid.NewGuid().ToString("N")),
                ExpiresAt = expiresAt ?? s_now.AddHours(1)
            };

            await Stored.CreateAsync(link);

            return link;
        }
    }

    private static async Task<Replacement> ReplacementAsync()
    {
        var person = new Person { Email = "user@test.local" };
        await new AsyncFakeRepository<Person, long>().CreateAsync(person); // assigns person.Id
        var delivered = new List<string>();
        var sender = new Mock<IEmailVerificationSender>();

        sender.Setup(s => s.SendAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<EmailSender?>()))
            .Callback<string, string, string?, EmailSender?>((_, token, _, _) => delivered.Add(token))
            .Returns(Task.CompletedTask);

        return new Replacement(
            new AsyncFakeRepository<EmailVerificationToken, long>(), new InMemoryWriteTransactions(), sender, delivered,
            person);
    }

    [UnitFact]
    public async Task GivenALiveLink_WhenReissuingAndSending_ThenItIsRetiredAndTheNewOneIsStoredAndSent()
    {
        // Given — UC-15 step 3. After a resend only the newest link works; otherwise "resend" would mean "add
        // another way in" rather than "replace the one you have".
        var fixture = await ReplacementAsync();
        var held = await fixture.LinkAsync();

        // When
        var link = await fixture.Service().ReissueAndSendAsync(fixture.Person);

        // Then the link held is retired, and the one live link is the one mailed, to the person's address
        Assert.False(link.Failed);
        Assert.True(held.Used);
        var sent = Assert.Single(fixture.Delivered);
        var live = Assert.Single(fixture.Links(), stored => !stored.Used);
        Assert.Equal(SingleUseTokenHash.Of(sent), live.TokenHash);
        Assert.Equal(fixture.Person.Id, live.PersonId);
        Assert.True(live.ExpiresAt > DateTime.UtcNow);
        fixture.Sender.Verify(s => s.SendAsync(fixture.Person.Email, sent, null, null), Times.Once);
    }

    [UnitFact]
    public async Task GivenTwoLiveLinks_WhenReissuingAndSending_ThenBothAreRetired()
    {
        // Given a person who holds two live links
        var fixture = await ReplacementAsync();
        var first = await fixture.LinkAsync();
        var second = await fixture.LinkAsync();

        // When
        var link = await fixture.Service().ReissueAndSendAsync(fixture.Person);

        // Then
        Assert.False(link.Failed);
        Assert.True(first.Used);
        Assert.True(second.Used);
        Assert.Single(fixture.Links(), stored => !stored.Used);
    }

    [UnitFact]
    public async Task GivenNoLinks_WhenReissuingAndSending_ThenALinkIsStillStoredAndSent()
    {
        // Given nothing to retire — the boundary of UC-15 step 3. A person can reach this state by letting
        // every link expire, and asking for a new one is exactly what they should then do.
        var fixture = await ReplacementAsync();

        // When
        var link = await fixture.Service().ReissueAndSendAsync(fixture.Person);

        // Then
        Assert.False(link.Failed);
        Assert.Equal(SingleUseTokenHash.Of(Assert.Single(fixture.Delivered)), Assert.Single(fixture.Links()).TokenHash);
    }

    [UnitFact]
    public async Task GivenAnExpiredLink_WhenReissuingAndSending_ThenItIsLeftAlone()
    {
        // Given a token already dead by AF-14a. UC-14 draws the same boundary for the same reason: rewriting
        // it would only make a dead token report a different reason for being dead.
        var fixture = await ReplacementAsync();
        var expired = await fixture.LinkAsync(expiresAt: s_now.AddHours(-1));

        // When
        await fixture.Service().ReissueAndSendAsync(fixture.Person);

        // Then
        Assert.False(expired.Used);
    }

    [UnitFact]
    public async Task GivenAnotherPersonHoldsALiveLink_WhenReissuingAndSending_ThenTheirLinkSurvives()
    {
        // Given the boundary of the retirement rule: it must reach the person's own links and stop
        var fixture = await ReplacementAsync();
        var other = new Person { Id = fixture.Person.Id + 1, Email = "other@test.local" };
        var theirs = await fixture.LinkAsync(other);
        await fixture.LinkAsync();

        // When
        await fixture.Service().ReissueAndSendAsync(fixture.Person);

        // Then
        Assert.False(theirs.Used);
        fixture.Sender.Verify(
            s => s.SendAsync(other.Email, It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<EmailSender?>()), Times.Never);
    }

    [UnitFact]
    public async Task GivenAPersonInAScopeWithALinkAndASender_WhenReissuingAndSending_ThenTheEmailCarriesThem()
    {
        // Given — the replacement is mailed as the first link was: the scope's page, the scope's sender
        var scope = new Scope
        {
            PublicId = Guid.NewGuid(),
            Name = "Fortuna",
            EmailVerificationUrl = "https://fortuna.test/verify-email",
            EmailSenderAddress = "fortuna@mg.example.com",
            EmailSenderName = "Fortuna"
        };
        var (service, sender) = await ServiceAsync(scope);

        // When
        await service.ReissueAndSendAsync(new Person { Email = "user@test.local", ScopeId = scope.Id });

        // Then
        sender.Verify(s => s.SendAsync("user@test.local", It.IsAny<string>(), "https://fortuna.test/verify-email",
            new EmailSender("fortuna@mg.example.com", "Fortuna", scope.PublicId)), Times.Once);
    }

    // The retirement and the new token are one transaction (#405): a link that cannot be stored leaves the ones
    // the person holds as they were. The fakes cannot undo a write, so these show what the service asks of the
    // transaction; UnstoredResentLinkTests shows the rollback against PostgreSQL.

    [UnitFact]
    public async Task GivenALiveLink_WhenReissuingAndSending_ThenTheRetirementAndTheNewTokenAreOneCommittedTransaction()
    {
        // Given
        var fixture = await ReplacementAsync();
        await fixture.LinkAsync();

        // When
        var link = await fixture.Service().ReissueAndSendAsync(fixture.Person);

        // Then
        Assert.False(link.Failed);
        Assert.Equal(1, fixture.Transactions.Begun);
        Assert.Equal(1, fixture.Transactions.Committed);
        Assert.Equal(0, fixture.Transactions.RolledBack);
    }

    [UnitFact]
    public async Task GivenALiveLink_WhenReissuingAndSending_ThenItIsRetiredInsideTheTransactionAndTheLinkIsMailedOnlyAfterTheCommit()
    {
        // Given — a link mailed before the commit could be one the database then dropped, beside links it had
        // not retired after all
        var fixture = await ReplacementAsync();
        await fixture.LinkAsync();
        var atTheRetirement = new List<(int Begun, int Committed, int Stored)>();
        var atTheSend = new List<(int Committed, int Live)>();
        var tokens = new ScriptedRepository<EmailVerificationToken, long>(fixture.Stored)
        {
            AfterUpdate = _ =>
            {
                atTheRetirement.Add((fixture.Transactions.Begun, fixture.Transactions.Committed, fixture.Links().Count));

                return Task.CompletedTask;
            }
        };

        fixture.Sender
            .Setup(s => s.SendAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<EmailSender?>()))
            .Callback(() => atTheSend.Add((fixture.Transactions.Committed, fixture.Links().Count(link => !link.Used))))
            .Returns(Task.CompletedTask);

        // When
        await fixture.Service(tokens).ReissueAndSendAsync(fixture.Person);

        // Then the link held was retired with the transaction open and the new token not yet stored, the links
        // before the insert (the order a hard delete takes them and then the person in); and the mail went out
        // once, with the transaction committed and the new link the one live link
        Assert.Equal([(1, 0, 1)], atTheRetirement);
        Assert.Equal([(1, 1)], atTheSend);
    }

    // Two replacements of one person's links at the same moment (#428): each takes the lock of the person's links
    // first in its transaction, before it reads them. LockOrderTests shows the wait, and the one live link it
    // leaves, against PostgreSQL.

    [UnitFact]
    public async Task GivenALiveLink_WhenReissuingAndSending_ThenThePersonsLinksAreLockedInsideTheTransactionBeforeAnyIsRetired()
    {
        // Given
        var fixture = await ReplacementAsync();
        var held = await fixture.LinkAsync();
        var atTheLock = new List<(long Person, int Begun, int Committed, bool Retired, int Stored)>();
        var writes = new InMemoryAtomicWrites
        {
            OnEmailVerificationLinksLock = personId => atTheLock.Add(
                (personId, fixture.Transactions.Begun, fixture.Transactions.Committed, held.Used, fixture.Links().Count))
        };

        // When
        var link = await fixture.Service(atomicWrites: writes).ReissueAndSendAsync(fixture.Person);

        // Then the person's lock was taken once, with the transaction open, the link held not yet retired and the
        // new one not yet stored
        Assert.False(link.Failed);
        Assert.Equal([(fixture.Person.Id, 1, 0, false, 1)], atTheLock);
    }

    [UnitFact]
    public async Task GivenAPerson_WhenIssuingAndSending_ThenTheLockOfTheirLinksIsNotTaken()
    {
        // Given the first link of a person just created (UC-06): it replaces none, and is stored outside any
        // transaction, where the lock would end with its statement
        var fixture = await ReplacementAsync();
        var locked = new List<long>();
        var writes = new InMemoryAtomicWrites { OnEmailVerificationLinksLock = locked.Add };

        // When
        var link = await fixture.Service(atomicWrites: writes).IssueAndSendAsync(fixture.Person);

        // Then
        Assert.False(link.Failed);
        Assert.Empty(locked);
        Assert.Equal(0, fixture.Transactions.Begun);
    }

    [UnitTheory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task GivenAWriteOfTheReplacementIsRefused_WhenReissuingAndSending_ThenTheErrorsAreReturnedTheTransactionIsNotCommittedAndNothingIsSent(
        bool refuseCreate, bool refuseUpdate)
    {
        // Given a live link, and a store that refuses its retirement or the new token
        var fixture = await ReplacementAsync();
        await fixture.LinkAsync();
        var tokens = new ScriptedRepository<EmailVerificationToken, long>(fixture.Stored)
        {
            CreateError = refuseCreate ? RelationalErrors.TransientMessage : null,
            UpdateError = refuseUpdate ? RelationalErrors.ConcurrencyMessage : null
        };

        // When
        var link = await fixture.Service(tokens).ReissueAndSendAsync(fixture.Person);

        // Then — the write's errors are the caller's to answer, and the transaction is left to roll back
        Assert.True(link.Failed);
        Assert.Equal([refuseCreate ? RelationalErrors.TransientMessage : RelationalErrors.ConcurrencyMessage], link.Errors);
        Assert.Equal(1, fixture.Transactions.Begun);
        Assert.Equal(0, fixture.Transactions.Committed);
        Assert.Equal(1, fixture.Transactions.RolledBack);
        Assert.Single(fixture.Links());
        fixture.Sender.VerifyNoOtherCalls();
    }

    [UnitFact]
    public async Task GivenAPersonJustCreated_WhenIssuingAndSending_ThenNoTransactionIsOpened()
    {
        // Given — UC-06 issues the first link with nothing to retire: one write, which needs no transaction
        var fixture = await ReplacementAsync();

        // When
        await fixture.Service().IssueAndSendAsync(fixture.Person);

        // Then
        Assert.Equal(0, fixture.Transactions.Begun);
        Assert.Single(fixture.Delivered);
    }
}
