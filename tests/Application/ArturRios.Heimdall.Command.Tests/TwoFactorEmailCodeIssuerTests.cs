using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Email;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Output;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using Moq;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for TwoFactorEmailCodeIssuer (FR-2F-03, FR-2F-08), the retire-then-issue step UC-11's
// AF-11g, UC-36's Email method and UC-46's reissue all now share.
//
// The retirement is the half worth testing hardest. It is what makes an email code single-use in
// practice — only the newest code for a configuration can ever be redeemed — and it is the half
// that would be easy to lose in a fourth caller written later, which is why the three copies became
// one.
public class TwoFactorEmailCodeIssuerTests
{
    private const string Email = "person@test.local";

    private sealed record Fixture(
        AsyncFakeRepository<TwoFactorEmailCode, long> EmailCodes,
        Mock<ITwoFactorEmailSender> Sender,
        TwoFactorAuth TwoFactorAuth)
    {
        public IScopeEmailSenders ScopeSenders { get; init; } = StubScopeEmailSenders.None;

        public IAtomicWrites AtomicWrites { get; init; } = InMemoryAtomicWrites.Instance;

        /// <summary>The transactions the issuer opened, and what became of them.</summary>
        public InMemoryWriteTransactions Transactions { get; } = new();

        public TwoFactorEmailCodeIssuer Issuer() =>
            new(EmailCodes, EmailCodes, Sender.Object, ScopeSenders, AtomicWrites, Transactions);

        public List<TwoFactorEmailCode> Codes() => [.. EmailCodes.Query()];

        /// <summary>The codes sent, as the sender saw them — the plaintext never leaves this call.</summary>
        public List<string> Sent { get; } = [];
    }

    /// <summary>The store, refusing the writes it is told to refuse, as a failed save would.</summary>
    private sealed class RefusingCodes(bool refuseCreate = false, bool refuseUpdate = false)
        : AsyncFakeRepository<TwoFactorEmailCode, long>, IAsyncRepository<TwoFactorEmailCode, long>
    {
        Task<DataOutput<long>> IAsyncRepository<TwoFactorEmailCode, long>.CreateAsync(
            TwoFactorEmailCode entity, CancellationToken cancellationToken) =>
            refuseCreate
                ? Task.FromResult(DataOutput<long>.New.WithError("The insert was refused."))
                : CreateAsync(entity, cancellationToken);

        Task<DataOutput<TwoFactorEmailCode>> IAsyncRepository<TwoFactorEmailCode, long>.UpdateAsync(
            TwoFactorEmailCode entity, CancellationToken cancellationToken) =>
            refuseUpdate
                ? Task.FromResult(DataOutput<TwoFactorEmailCode>.New.WithError("The update was refused."))
                : UpdateAsync(entity, cancellationToken);
    }

    /// <summary>The store, handing its rows newest first, as a table does not keep them by id, and keeping the order they are written in.</summary>
    private sealed class NewestFirstCodes
        : AsyncFakeRepository<TwoFactorEmailCode, long>, IAsyncRepository<TwoFactorEmailCode, long>,
            IAsyncReadOnlyRepository<TwoFactorEmailCode, long>
    {
        public List<long> Updated { get; } = [];

        IQueryable<TwoFactorEmailCode> IAsyncReadOnlyRepository<TwoFactorEmailCode, long>.Query() => Query().Reverse();

        Task<DataOutput<TwoFactorEmailCode>> IAsyncRepository<TwoFactorEmailCode, long>.UpdateAsync(
            TwoFactorEmailCode entity, CancellationToken cancellationToken)
        {
            Updated.Add(entity.Id);

            return UpdateAsync(entity, cancellationToken);
        }
    }

    private static Fixture NewFixture(AsyncFakeRepository<TwoFactorEmailCode, long>? emailCodes = null)
    {
        var sender = new Mock<ITwoFactorEmailSender>();
        var fixture = new Fixture(
            emailCodes ?? new AsyncFakeRepository<TwoFactorEmailCode, long>(),
            sender,
            new TwoFactorAuth { Id = 7, PersonId = 10, IsActive = true, EmailEnabled = true });

        sender
            .Setup(s => s.SendAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<EmailSender?>()))
            .Callback<string, string, EmailSender?>((_, code, _) => fixture.Sent.Add(code))
            .Returns(Task.CompletedTask);

        return fixture;
    }

    private static Task<long> SeedCodeAsync(
        Fixture fixture, bool used = false, TimeSpan? remainingLife = null) =>
        SeedAsync(fixture, new TwoFactorEmailCode
        {
            TwoFactorAuthId = fixture.TwoFactorAuth.Id,
            CodeHash = [9, 9, 9],
            Salt = [1, 1, 1],
            ExpiresAt = DateTime.UtcNow.Add(remainingLife ?? TimeSpan.FromMinutes(10)),
            Used = used
        });

    private static async Task<long> SeedAsync(Fixture fixture, TwoFactorEmailCode code)
    {
        await fixture.EmailCodes.CreateAsync(code);

        return code.Id;
    }

    [UnitFact]
    public async Task GivenNoOutstandingCode_WhenReissuing_ThenOneSixDigitCodeIsStoredHashedAndSent()
    {
        // Given
        var fixture = NewFixture();

        // When
        var errors = await fixture.Issuer().ReissueAsync(fixture.TwoFactorAuth, Email);

        // Then
        Assert.Null(errors);

        var code = Assert.Single(fixture.Codes());

        Assert.Equal(fixture.TwoFactorAuth.Id, code.TwoFactorAuthId);
        Assert.False(code.Used);
        Assert.NotEmpty(code.CodeHash);
        Assert.NotEmpty(code.Salt);

        // Then — six digits, and nothing else: a letter would not survive a caller typing it back
        var sent = Assert.Single(fixture.Sent);

        Assert.Equal(6, sent.Length);
        Assert.All(sent, character => Assert.True(char.IsAsciiDigit(character)));

        // Then — the plaintext is never stored, only its hash (NFR-16's reasoning, applied here)
        Assert.DoesNotContain(fixture.Codes(), stored => stored.CodeHash.Length == sent.Length &&
                                                         System.Text.Encoding.UTF8.GetString(stored.CodeHash) == sent);
    }

    [UnitFact]
    public async Task GivenTheIssuedCode_WhenReissuing_ThenItExpiresOnFR2F03Schedule()
    {
        // Given — the ten minutes FR-2F-03 promises, read from the one place that states it
        var fixture = NewFixture();
        var before = DateTime.UtcNow;

        // When
        await fixture.Issuer().ReissueAsync(fixture.TwoFactorAuth, Email);

        // Then — bracketed by the call rather than compared to a single instant, since the clock
        // moves between the two reads
        var code = Assert.Single(fixture.Codes());

        Assert.InRange(
            code.ExpiresAt,
            before.Add(TwoFactorLifetimes.EmailCode),
            DateTime.UtcNow.Add(TwoFactorLifetimes.EmailCode));
    }

    [UnitFact]
    public async Task GivenOutstandingCodes_WhenReissuing_ThenEveryOneIsRetiredFirst()
    {
        // Given — two live codes, which should not happen but must not survive if it does: the
        // retirement is what leaves exactly one redeemable code per configuration
        var fixture = NewFixture();
        await SeedCodeAsync(fixture);
        await SeedCodeAsync(fixture);

        // When
        var errors = await fixture.Issuer().ReissueAsync(fixture.TwoFactorAuth, Email);

        // Then
        Assert.Null(errors);
        Assert.Equal(3, fixture.Codes().Count);
        Assert.Single(fixture.Codes(), code => !code.Used);
    }

    [UnitFact]
    public async Task GivenAnExpiredOrUsedCode_WhenReissuing_ThenNeitherIsDisturbed()
    {
        // Given — a code already spent and one already lapsed. Neither is outstanding, so neither is
        // the retirement's business; rewriting them would be a write for nothing.
        var fixture = NewFixture();
        var usedId = await SeedCodeAsync(fixture, used: true);
        var expiredId = await SeedCodeAsync(fixture, remainingLife: TimeSpan.FromMinutes(-1));

        // When
        await fixture.Issuer().ReissueAsync(fixture.TwoFactorAuth, Email);

        // Then — the used one is still used, the expired one still unused, and a third was added
        var codes = fixture.Codes();

        Assert.Equal(3, codes.Count);
        Assert.True(codes.Single(code => code.Id == usedId).Used);
        Assert.False(codes.Single(code => code.Id == expiredId).Used);
    }

    [UnitFact]
    public async Task GivenOutstandingCodes_WhenRetiringWithoutReissuing_ThenNoNewCodeIsIssuedOrSent()
    {
        // Given — UC-36 deselecting the Email method: the outstanding code should stop working, and
        // nothing should replace it
        var fixture = NewFixture();
        await SeedCodeAsync(fixture);

        // When
        var errors = await fixture.Issuer().RetireOutstandingAsync(fixture.TwoFactorAuth.Id);

        // Then
        Assert.Null(errors);
        Assert.All(fixture.Codes(), code => Assert.True(code.Used));
        Assert.Empty(fixture.Sent);
    }

    [UnitFact]
    public async Task GivenAnotherConfigurationsCode_WhenReissuing_ThenItIsLeftAlone()
    {
        // Given — retirement is scoped to the configuration, not the table. A shared mailbox or a
        // reused address must not cost somebody else their live code.
        var fixture = NewFixture();
        var otherId = await SeedAsync(fixture, new TwoFactorEmailCode
        {
            TwoFactorAuthId = fixture.TwoFactorAuth.Id + 1,
            CodeHash = [8, 8, 8],
            Salt = [2, 2, 2],
            ExpiresAt = DateTime.UtcNow.AddMinutes(10),
            Used = false
        });

        // When
        await fixture.Issuer().ReissueAsync(fixture.TwoFactorAuth, Email);

        // Then
        Assert.False(fixture.Codes().Single(code => code.Id == otherId).Used);
    }

    [UnitFact]
    public async Task GivenTwoReissues_WhenTheCodesAreCompared_ThenTheSecondIsNotTheFirst()
    {
        // Given — a reissue that returned the same digits would make "ask for another" useless to
        // the person it exists for, and would not retire anything meaningful
        var fixture = NewFixture();

        // When
        await fixture.Issuer().ReissueAsync(fixture.TwoFactorAuth, Email);
        await fixture.Issuer().ReissueAsync(fixture.TwoFactorAuth, Email);

        // Then
        Assert.Equal(2, fixture.Sent.Count);
        Assert.NotEqual(fixture.Sent[0], fixture.Sent[1]);

        // Then — and only the newer one is still redeemable
        Assert.Single(fixture.Codes(), code => !code.Used);
    }

    [UnitFact]
    public async Task GivenTheAddressPassedIn_WhenReissuing_ThenThatIsWhereTheCodeGoes()
    {
        // The address is the caller of this service's to supply, and every caller supplies the
        // person's stored one. Pinned here so the parameter cannot quietly become something else.
        var fixture = NewFixture();

        // When
        await fixture.Issuer().ReissueAsync(fixture.TwoFactorAuth, Email);

        // Then
        fixture.Sender.Verify(
            sender => sender.SendAsync(Email, It.IsAny<string>(), It.IsAny<EmailSender?>()), Times.Once);
    }

    [UnitFact]
    public async Task GivenTheNewCodeCannotBeStored_WhenReissuing_ThenTheErrorIsReturnedAndNothingIsSent()
    {
        // Given — a code that was never saved could not be redeemed, so it must not be mailed either
        var fixture = NewFixture(new RefusingCodes(refuseCreate: true));

        // When
        var errors = await fixture.Issuer().ReissueAsync(fixture.TwoFactorAuth, Email);

        // Then
        Assert.Equal(["The insert was refused."], errors);
        Assert.Empty(fixture.Codes());
        Assert.Empty(fixture.Sent);
    }

    // The moment a caller is told of (UC-36, FR-PE-16, #420): the hand-over of the code to the sender. Whatever
    // fails before it mailed nothing.

    [UnitFact]
    public async Task GivenACallerAsksWhenTheCodeIsHandedOver_WhenReissuing_ThenItIsToldOnceAfterTheScopesSenderIsReadAndBeforeTheMail()
    {
        // Given a caller that notes what had happened by the time it was told
        var senders = new StubScopeEmailSenders();
        var fixture = NewFixture() with { ScopeSenders = senders };
        var told = new List<(int Committed, int SendersRead, int Sent)>();

        // When
        var errors = await fixture.Issuer().ReissueAsync(
            fixture.TwoFactorAuth,
            Email,
            () => told.Add((fixture.Transactions.Committed, senders.PersonIdsAsked.Count, fixture.Sent.Count)));

        // Then — the code is stored and its sender read, and nothing is mailed yet
        Assert.Null(errors);
        Assert.Equal([(1, 1, 0)], told);
        Assert.Single(fixture.Sent);
    }

    [UnitTheory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task GivenAWriteOfTheReissueIsRefused_WhenACallerAsksWhenTheCodeIsHandedOver_ThenItIsNeverTold(
        bool refuseCreate, bool refuseUpdate)
    {
        // Given a store that refuses the new code, or the retirement of the one outstanding
        var fixture = NewFixture(new RefusingCodes(refuseCreate, refuseUpdate));
        await SeedCodeAsync(fixture);
        var told = 0;

        // When
        var errors = await fixture.Issuer().ReissueAsync(fixture.TwoFactorAuth, Email, () => told++);

        // Then
        Assert.NotNull(errors);
        Assert.Equal(0, told);
        Assert.Equal(0, fixture.Transactions.Committed);
    }

    [UnitFact]
    public async Task GivenTheReadOfTheScopesSenderThrows_WhenACallerAsksWhenTheCodeIsHandedOver_ThenItIsNeverToldThoughTheCodeIsStored()
    {
        // Given the read of the scope's sender (FR-SR-17), which follows the commit of the code, throwing
        var failure = new InvalidOperationException("The sender could not be read.");
        var fixture = NewFixture() with { ScopeSenders = new FailingScopeEmailSenders(failure) };
        var told = 0;

        // When
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Issuer().ReissueAsync(fixture.TwoFactorAuth, Email, () => told++));

        // Then — the code is stored, and nothing was handed to the sender: the caller is not told
        Assert.Same(failure, thrown);
        Assert.Equal(0, told);
        Assert.Equal(1, fixture.Transactions.Committed);
        Assert.Single(fixture.Codes());
        Assert.Empty(fixture.Sent);
    }

    [UnitFact]
    public async Task GivenTheSenderThrows_WhenACallerAsksWhenTheCodeIsHandedOver_ThenItWasToldBeforeTheFailure()
    {
        // Given a sender that throws: the code was handed to it by then, which is what the caller must be able
        // to tell
        var fixture = NewFixture();
        fixture.Sender
            .Setup(sender => sender.SendAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<EmailSender?>()))
            .ThrowsAsync(new InvalidOperationException("The sender failed."));
        var told = 0;

        // When
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Issuer().ReissueAsync(fixture.TwoFactorAuth, Email, () => told++));

        // Then
        Assert.Equal(1, told);
        Assert.Single(fixture.Codes());
    }

    [UnitFact]
    public async Task GivenAnOutstandingCodeCannotBeRetired_WhenReissuing_ThenTheErrorIsReturnedAndNoCodeIsIssued()
    {
        // Given — a live code the store will not mark used. Issuing beside it would leave two redeemable codes,
        // which is what the retirement exists to prevent.
        var fixture = NewFixture(new RefusingCodes(refuseUpdate: true));
        await SeedCodeAsync(fixture);

        // When
        var errors = await fixture.Issuer().ReissueAsync(fixture.TwoFactorAuth, Email);

        // Then
        Assert.Equal(["The update was refused."], errors);
        Assert.Single(fixture.Codes());
        Assert.Empty(fixture.Sent);
    }

    // The retirement and the new code are one transaction (#403): a code that cannot be stored leaves the one
    // the person holds as it was. The fakes cannot undo a write, so these show what the issuer asks of the
    // transaction; UnstoredTwoFactorCodeTests shows the rollback against PostgreSQL.

    [UnitFact]
    public async Task GivenOutstandingCodes_WhenReissuing_ThenTheRetirementAndTheNewCodeAreOneCommittedTransaction()
    {
        // Given
        var fixture = NewFixture();
        await SeedCodeAsync(fixture);

        // When
        var errors = await fixture.Issuer().ReissueAsync(fixture.TwoFactorAuth, Email);

        // Then
        Assert.Null(errors);
        Assert.Equal(1, fixture.Transactions.Begun);
        Assert.Equal(1, fixture.Transactions.Committed);
        Assert.Equal(0, fixture.Transactions.RolledBack);
    }

    [UnitTheory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task GivenAWriteOfTheReissueIsRefused_WhenReissuing_ThenTheTransactionIsNotCommittedAndNothingIsSent(
        bool refuseCreate, bool refuseUpdate)
    {
        // Given
        var fixture = NewFixture(new RefusingCodes(refuseCreate, refuseUpdate));
        await SeedCodeAsync(fixture);

        // When
        var errors = await fixture.Issuer().ReissueAsync(fixture.TwoFactorAuth, Email);

        // Then
        Assert.NotNull(errors);
        Assert.Equal(1, fixture.Transactions.Begun);
        Assert.Equal(0, fixture.Transactions.Committed);
        Assert.Equal(1, fixture.Transactions.RolledBack);
        Assert.Empty(fixture.Sent);
    }

    [UnitFact]
    public async Task GivenAnOutstandingCode_WhenReissuing_ThenTheConfigurationIsLockedInTheTransactionBeforeACodeIsWritten()
    {
        // Given — the order a delete of the configuration takes the rows in: the configuration, then its
        // codes (IScopeCascades, "Where a parent goes first"). Taken the other way round, the two wait for
        // each other.
        var atomicWrites = new Mock<IAtomicWrites>();
        var fixture = NewFixture() with { AtomicWrites = atomicWrites.Object };
        await SeedCodeAsync(fixture);
        var seenAtTheLock = new List<(int Begun, int Committed, int Live, int Stored)>();

        atomicWrites
            .Setup(writes => writes.LockTwoFactorAuthAsync(fixture.TwoFactorAuth))
            .Callback(() => seenAtTheLock.Add((
                fixture.Transactions.Begun, fixture.Transactions.Committed,
                fixture.Codes().Count(code => !code.Used), fixture.Codes().Count)))
            .Returns(Task.CompletedTask);

        // When
        await fixture.Issuer().ReissueAsync(fixture.TwoFactorAuth, Email);

        // Then — once, with the transaction open and the seeded code still the only one, and still live
        Assert.Equal([(1, 0, 1, 1)], seenAtTheLock);
    }

    [UnitFact]
    public async Task GivenSeveralOutstandingCodesReadOutOfOrder_WhenReissuing_ThenTheyAreRetiredInAscendingIdOrder()
    {
        // Given — several rows of one kind are written by id (#383), whatever order the table hands them in
        var codes = new NewestFirstCodes();
        var fixture = NewFixture(codes);
        var first = await SeedCodeAsync(fixture);
        var second = await SeedCodeAsync(fixture);
        var third = await SeedCodeAsync(fixture);

        // When
        await fixture.Issuer().ReissueAsync(fixture.TwoFactorAuth, Email);

        // Then
        Assert.Equal([first, second, third], codes.Updated);
    }

    [UnitFact]
    public async Task GivenAnOutstandingCodeCannotBeRetired_WhenRetiring_ThenTheErrorIsReturned()
    {
        // Given
        var fixture = NewFixture(new RefusingCodes(refuseUpdate: true));
        await SeedCodeAsync(fixture);

        // When
        var errors = await fixture.Issuer().RetireOutstandingAsync(fixture.TwoFactorAuth.Id);

        // Then
        Assert.Equal(["The update was refused."], errors);
        Assert.Empty(fixture.Sent);
    }

    [UnitFact]
    public async Task GivenAUserOfAScopeWithASender_WhenReissuing_ThenTheCodeEmailCarriesTheScopeSender()
    {
        // Given
        var scopeSenders = new StubScopeEmailSenders(new EmailSender("moneta@mg.example.com", "Moneta"));
        var fixture = NewFixture() with { ScopeSenders = scopeSenders };

        // When
        await fixture.Issuer().ReissueAsync(fixture.TwoFactorAuth, Email);

        // Then
        fixture.Sender.Verify(sender => sender.SendAsync(Email, It.IsAny<string>(),
            new EmailSender("moneta@mg.example.com", "Moneta")), Times.Once);
        Assert.Equal([fixture.TwoFactorAuth.PersonId], scopeSenders.PersonIdsAsked);
    }

    [UnitFact]
    public async Task GivenARequestsToken_WhenReissuing_ThenTheScopeSenderLookupGetsIt()
    {
        // Given
        var scopeSenders = new StubScopeEmailSenders();
        var fixture = NewFixture() with { ScopeSenders = scopeSenders };
        using var cancellation = new CancellationTokenSource();

        // When
        await fixture.Issuer().ReissueAsync(fixture.TwoFactorAuth, Email, cancellation.Token);

        // Then
        Assert.Equal([fixture.TwoFactorAuth.PersonId], scopeSenders.PersonIdsAsked);
        Assert.Equal([cancellation.Token], scopeSenders.TokensAsked);
    }
}
