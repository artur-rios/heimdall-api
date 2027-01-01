using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using Moq;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for ResendVerificationEmailCommandHandler (UC-15). Cover the main flow, AF-15a, AF-15b and
// AF-15c (the person's account-email budget, FR-PE-16) and the three decisions the use case leaves
// open: every
// outstanding live token is retired before a new one is issued, a bearer token naming no existing
// person answers "person not found", and a logically deleted person is still served.
//
// The send is the point of this use case, so IEmailVerificationService is a Moq mock that is verified
// rather than ignored: issuing the token is that service's job (UC-06 built it), and this handler's
// job is deciding whether and when to call it.
public class ResendVerificationEmailCommandHandlerTests
{
    private static readonly DateTime s_now = DateTime.UtcNow;

    private static readonly EmailVerificationOptions s_verificationOptions =
        new() { TokenLifetime = TimeSpan.FromHours(24) };

    private static readonly TimeSpan s_cooldown = TimeSpan.FromMinutes(5);

    private sealed record Fixture(
        AsyncFakeRepository<Person, long> Persons,
        AsyncFakeRepository<EmailVerificationToken, long> Tokens,
        Mock<IEmailVerificationService> EmailVerification,
        Person Person)
    {
        /// <summary>The waits the handler advised, as the <c>Retry-After</c> of its refusals.</summary>
        public RecordingRetryAfterAdvisor RetryAfter { get; } = new();

        public ResendVerificationEmailCommandHandler Handler(TimeSpan? cooldown = null) =>
            new(Persons, Tokens, Tokens, EmailVerification.Object,
                new AdminEmailOptions { Cooldown = cooldown ?? s_cooldown }, InMemoryAtomicWrites.Instance, RetryAfter);

        /// <summary>The command the controller would build for this fixture's person.</summary>
        public ResendVerificationEmailCommand Command() => new()
        {
            ActingPersonId = Person.PublicId,
            ActingRole = (int)Roles.SystemAdmin
        };
    }

    /// <summary>
    ///     Seeds one person and returns the repositories the handler is built from. Tokens are added
    ///     per test, since which ones exist is the subject.
    /// </summary>
    private static async Task<Fixture> FixtureAsync(bool isDeleted = false, bool emailVerified = false)
    {
        var persons = new AsyncFakeRepository<Person, long>();
        var person = new Person
        {
            PublicId = Guid.NewGuid(),
            Name = "person",
            Email = "person@test.local",
            RoleId = (long)Roles.SystemAdmin,
            EmailVerified = emailVerified,
            IsDeleted = isDeleted
        };

        await persons.CreateAsync(person); // assigns person.Id

        return new Fixture(
            persons,
            new AsyncFakeRepository<EmailVerificationToken, long>(),
            SentLinks.Verification(),
            person);
    }

    /// <summary>
    ///     Adds a verification token for a person. The <c>Person</c> navigation is set explicitly
    ///     because <see cref="AsyncFakeRepository{T, TKey}" /> is an in-memory list and resolves no
    ///     <c>Include</c>.
    /// </summary>
    private static async Task<EmailVerificationToken> TokenForAsync(
        AsyncFakeRepository<EmailVerificationToken, long> tokens,
        Person person,
        string value,
        DateTime? expiresAt = null,
        bool used = false)
    {
        var token = new EmailVerificationToken
        {
            PersonId = person.Id,
            Person = person,
            TokenHash = SingleUseTokenHash.Of(value),
            ExpiresAt = expiresAt ?? s_now.AddHours(1),
            Used = used
        };

        await tokens.CreateAsync(token);

        return token;
    }

    [UnitFact]
    public async Task GivenUnverifiedPerson_WhenHandlingResendVerificationEmail_ThenVerificationEmailIsIssuedAndSent()
    {
        // Given a person whose address is not yet verified, holding the token UC-06 issued
        var fixture = await FixtureAsync();
        await TokenForAsync(fixture.Tokens, fixture.Person, "original-token");

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command());

        // Then — response
        Assert.True(output.Success);
        Assert.Empty(output.Errors);
        Assert.Contains(AuthMessages.VerificationEmailSent, output.Messages);

        // Then — UC-15 steps 4 and 5 (FR-EV-04), delegated to the service UC-06 built
        fixture.EmailVerification.Verify(
            service => service.IssueAndSendAsync(fixture.Person), Times.Once);
    }

    [UnitFact]
    public async Task GivenUnverifiedPersonWithNoTokens_WhenHandlingResendVerificationEmail_ThenEmailIsStillSent()
    {
        // Given nothing to retire — the boundary of UC-15 step 3. A person can reach this state by
        // letting every link expire, and asking for a new one is exactly what they should then do.
        var fixture = await FixtureAsync();

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command());

        // Then
        Assert.True(output.Success);
        fixture.EmailVerification.Verify(
            service => service.IssueAndSendAsync(fixture.Person), Times.Once);
    }

    [UnitFact]
    public async Task GivenOutstandingLiveToken_WhenHandlingResendVerificationEmail_ThenItIsRetired()
    {
        // Given — UC-15 step 3. After a resend only the newest link works; otherwise "resend" would
        // mean "add another way in" rather than "replace the one you have".
        var fixture = await FixtureAsync();
        var outstanding = await TokenForAsync(fixture.Tokens, fixture.Person, "original-token");

        // When
        await fixture.Handler().HandleAsync(fixture.Command());

        // Then
        Assert.True(outstanding.Used);
    }

    [UnitFact]
    public async Task GivenTwoOutstandingLiveTokens_WhenHandlingResendVerificationEmail_ThenBothAreRetired()
    {
        // Given a person who has already resent once, so two links are live
        var fixture = await FixtureAsync();
        var first = await TokenForAsync(fixture.Tokens, fixture.Person, "first-token");
        var second = await TokenForAsync(fixture.Tokens, fixture.Person, "second-token");

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command());

        // Then
        Assert.True(output.Success);
        Assert.True(first.Used);
        Assert.True(second.Used);
    }

    [UnitFact]
    public async Task GivenAnExpiredToken_WhenHandlingResendVerificationEmail_ThenItIsLeftAlone()
    {
        // Given a token already dead by AF-14a. UC-14 draws the same boundary for the same reason:
        // rewriting it would only make a dead token report a different reason for being dead.
        var fixture = await FixtureAsync();
        var expired = await TokenForAsync(
            fixture.Tokens, fixture.Person, "stale-token", s_now.AddHours(-1));

        // When
        await fixture.Handler().HandleAsync(fixture.Command());

        // Then
        Assert.False(expired.Used);
    }

    [UnitFact]
    public async Task GivenAnotherPersonHoldsALiveToken_WhenHandlingResendVerificationEmail_ThenTheirTokenSurvives()
    {
        // Given the boundary of the retirement rule: it must reach the caller's own tokens and stop
        var fixture = await FixtureAsync();
        var other = new Person { Email = "other@test.local", RoleId = (long)Roles.SystemAdmin };
        await fixture.Persons.CreateAsync(other);
        var theirToken = await TokenForAsync(fixture.Tokens, other, "their-token");
        await TokenForAsync(fixture.Tokens, fixture.Person, "original-token");

        // When
        await fixture.Handler().HandleAsync(fixture.Command());

        // Then
        Assert.False(theirToken.Used);
        fixture.EmailVerification.Verify(
            service => service.IssueAndSendAsync(other), Times.Never);
    }

    [UnitFact]
    public async Task GivenAlreadyVerifiedPerson_WhenHandlingResendVerificationEmail_ThenReturnsEmailAlreadyVerifiedError()
    {
        // Given — AF-15a: a link mailed to a verified address can do nothing when clicked
        var fixture = await FixtureAsync(emailVerified: true);

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command());

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.EmailAlreadyVerified, output.Errors);
    }

    [UnitFact]
    public async Task GivenAlreadyVerifiedPerson_WhenHandlingResendVerificationEmail_ThenNothingIsRetiredAndNothingIsSent()
    {
        // Given — AF-15a is checked before UC-15 step 3, so a refused request writes nothing
        var fixture = await FixtureAsync(emailVerified: true);
        var outstanding = await TokenForAsync(fixture.Tokens, fixture.Person, "original-token");

        // When
        await fixture.Handler().HandleAsync(fixture.Command());

        // Then
        Assert.False(outstanding.Used);
        fixture.EmailVerification.Verify(
            service => service.IssueAndSendAsync(It.IsAny<Person>()), Times.Never);
    }

    [UnitFact]
    public async Task GivenActorNamesNoExistingPerson_WhenHandlingResendVerificationEmail_ThenReturnsPersonNotFoundError()
    {
        // Given a valid bearer token that outlived the person it names. Authentication runs in
        // ClaimsOnly mode — no database read per request — so a hard deletion (UC-10) leaves the token
        // working and the person gone. There is no address to send to.
        var fixture = await FixtureAsync();

        // When
        var output = await fixture.Handler().HandleAsync(new ResendVerificationEmailCommand
        {
            ActingPersonId = Guid.NewGuid(),
            ActingRole = (int)Roles.SystemAdmin
        });

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.PersonNotFound, output.Errors);
        fixture.EmailVerification.Verify(
            service => service.IssueAndSendAsync(It.IsAny<Person>()), Times.Never);
    }

    [UnitFact]
    public async Task GivenLogicallyDeletedPerson_WhenHandlingResendVerificationEmail_ThenEmailIsStillSent()
    {
        // Given a deletion that landed after the caller's token was issued. UC-15 defines exactly one
        // alternative flow, so refusing here would be inventing a second — and verifying grants
        // nothing on its own, since UC-11 refuses their login by AF-11c either way.
        var fixture = await FixtureAsync(isDeleted: true);

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command());

        // Then
        Assert.True(output.Success);
        fixture.EmailVerification.Verify(
            service => service.IssueAndSendAsync(fixture.Person), Times.Once);
    }

    // AF-15b and AF-15c (FR-PE-16): the resend is charged to the person's account-email budget — one
    // per cooldown, five a day — reserved before anything is retired or sent.

    [UnitFact]
    public async Task GivenASendReservedInsideTheCooldown_WhenHandlingResendVerificationEmail_ThenRefusedAndNothingRetiredOrSent()
    {
        // Given the person's own requests had an account email sent a minute ago
        var fixture = await FixtureAsync();
        fixture.Person.AccountEmailLastSentAt = s_now.AddMinutes(-1);
        var live = await TokenForAsync(fixture.Tokens, fixture.Person, "live-token");

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command());

        // Then — refused, and the link the person already has still works
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.EmailSentRecently, output.Errors);
        Assert.False(live.Used);
        fixture.EmailVerification.Verify(
            service => service.IssueAndSendAsync(It.IsAny<Person>()), Times.Never);
    }

    [UnitFact]
    public async Task GivenTheDaysAccountEmailsAreSpent_WhenHandlingResendVerificationEmail_ThenRefusedWithTheDailyLimit()
    {
        // Given five sends in a window that is still open, the last well outside the cooldown
        var fixture = await FixtureAsync();
        fixture.Person.AccountEmailsSent = AccountEmailBudget.MaxPerDay;
        fixture.Person.AccountEmailWindowEndsAt = s_now.AddHours(10);
        fixture.Person.AccountEmailLastSentAt = s_now.AddHours(-2);

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command());

        // Then
        Assert.Contains(AuthMessages.AccountEmailLimitReached, output.Errors);
        fixture.EmailVerification.Verify(
            service => service.IssueAndSendAsync(It.IsAny<Person>()), Times.Never);
    }

    [UnitFact]
    public async Task GivenASpentWindowThatHasEnded_WhenHandlingResendVerificationEmail_ThenSentAndANewWindowOpens()
    {
        // Given
        var fixture = await FixtureAsync();
        fixture.Person.AccountEmailsSent = AccountEmailBudget.MaxPerDay;
        fixture.Person.AccountEmailWindowEndsAt = s_now.AddMinutes(-1);
        fixture.Person.AccountEmailLastSentAt = s_now.AddDays(-1);

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command());

        // Then
        Assert.True(output.Success);
        Assert.Equal(1, fixture.Person.AccountEmailsSent);
        Assert.True(fixture.Person.AccountEmailWindowEndsAt > s_now.AddHours(23));
    }

    [UnitFact]
    public async Task GivenAResendIsSent_WhenHandlingResendVerificationEmail_ThenItIsChargedToTheBudget()
    {
        // Given
        var fixture = await FixtureAsync();

        // When
        await fixture.Handler().HandleAsync(fixture.Command());

        // Then
        Assert.Equal(1, fixture.Person.AccountEmailsSent);
        Assert.NotNull(fixture.Person.AccountEmailLastSentAt);
    }

    [UnitFact]
    public async Task GivenALinkAnAdministratorJustMailed_WhenHandlingResendVerificationEmail_ThenThePersonMayStillAskOnce()
    {
        // Given a link issued a minute ago by UC-06 or UC-51 — administrator mail is not charged to the
        // person's own budget, and the person's first resend is
        var fixture = await FixtureAsync();
        await TokenForAsync(fixture.Tokens, fixture.Person, "admin-token", s_now + s_verificationOptions.TokenLifetime - TimeSpan.FromMinutes(1));

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command());

        // Then
        Assert.True(output.Success);
    }

    [UnitFact]
    public async Task GivenTheCooldownIsSwitchedOff_WhenHandlingResendVerificationEmail_ThenASendAMomentAgoDoesNotStopIt()
    {
        // Given HEIMDALL_ADMIN_EMAIL_COOLDOWN_IN_SECONDS=0; the daily cap still applies
        var fixture = await FixtureAsync();
        fixture.Person.AccountEmailLastSentAt = s_now;

        // When
        var output = await fixture.Handler(TimeSpan.Zero).HandleAsync(fixture.Command());

        // Then
        Assert.True(output.Success);
    }

    [UnitFact]
    public async Task GivenAVerifiedPersonWithASpentBudget_WhenHandlingResendVerificationEmail_ThenAF15aAnswersAndNothingIsCharged()
    {
        // Given — AF-15a is the more useful answer: waiting would not help
        var fixture = await FixtureAsync(emailVerified: true);
        fixture.Person.AccountEmailLastSentAt = s_now.AddMinutes(-1);

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command());

        // Then
        Assert.Contains(AuthMessages.EmailAlreadyVerified, output.Errors);
        Assert.Equal(0, fixture.Person.AccountEmailsSent);
    }

    // The refusals advise how long to wait, as the 429's Retry-After: the window's end for the daily
    // limit, the cooldown's end for the cooldown.

    [UnitFact]
    public async Task GivenTheDaysAccountEmailsAreSpent_WhenHandlingResendVerificationEmail_ThenTheWaitUntilTheWindowEndsIsAdvised()
    {
        // Given a window ending in ten hours
        var fixture = await FixtureAsync();
        fixture.Person.AccountEmailsSent = AccountEmailBudget.MaxPerDay;
        fixture.Person.AccountEmailWindowEndsAt = DateTime.UtcNow.AddHours(10);
        fixture.Person.AccountEmailLastSentAt = DateTime.UtcNow.AddHours(-2);

        // When
        await fixture.Handler().HandleAsync(fixture.Command());

        // Then
        var wait = Assert.Single(fixture.RetryAfter.Advised);
        Assert.InRange(wait, TimeSpan.FromHours(10) - TimeSpan.FromMinutes(1), TimeSpan.FromHours(10));
    }

    [UnitFact]
    public async Task GivenASendInsideTheCooldown_WhenHandlingResendVerificationEmail_ThenTheWaitUntilTheCooldownEndsIsAdvised()
    {
        // Given a send a minute into a five-minute cooldown
        var fixture = await FixtureAsync();
        fixture.Person.AccountEmailLastSentAt = DateTime.UtcNow.AddMinutes(-1);

        // When
        await fixture.Handler().HandleAsync(fixture.Command());

        // Then
        var wait = Assert.Single(fixture.RetryAfter.Advised);
        Assert.InRange(wait, TimeSpan.FromMinutes(4) - TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(4));
    }

    [UnitFact]
    public async Task GivenAResendIsSent_WhenHandlingResendVerificationEmail_ThenNoWaitIsAdvised()
    {
        // Given
        var fixture = await FixtureAsync();

        // When
        await fixture.Handler().HandleAsync(fixture.Command());

        // Then
        Assert.Empty(fixture.RetryAfter.Advised);
    }

    [UnitFact]
    public async Task GivenTheLinksTokenCouldNotBeStored_WhenHandlingResendVerificationEmail_ThenTheWritesErrorsAreTheAnswer()
    {
        // Given the service mailed nothing and handed the failed write's errors back (#394)
        var fixture = await FixtureAsync();
        fixture.EmailVerification
            .Setup(service => service.IssueAndSendAsync(fixture.Person))
            .ReturnsAsync(new LinkIssueResult([RelationalErrors.TransientMessage]));

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command());

        // Then the person is answered the failure, not "sent"
        Assert.False(output.Success);
        Assert.Equal([RelationalErrors.TransientMessage], output.Errors);
        Assert.Null(output.Data);
        Assert.DoesNotContain(AuthMessages.VerificationEmailSent, output.Messages);
    }
}
