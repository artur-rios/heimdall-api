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
// AF-15c (the person's account-email budget, FR-PE-16) and the decisions the use case leaves open: a
// bearer token naming no existing person answers "person not found", and a logically deleted person is
// still served.
//
// The send is the point of this use case, so IEmailVerificationService is a Moq mock that is verified
// rather than ignored: replacing the person's links is that service's job, and this handler's job is
// deciding whether and when to call it. Since #405 the retirement of the earlier links is the service's
// too, one transaction with the new token (ReissueAndSendAsync): which links it retires and which it
// leaves alone is shown in EmailVerificationServiceTests, and against PostgreSQL in
// AuthControllerResendVerificationTests and UnstoredResentLinkTests.
public class ResendVerificationEmailCommandHandlerTests
{
    private static readonly DateTime s_now = DateTime.UtcNow;

    private static readonly TimeSpan s_cooldown = TimeSpan.FromMinutes(5);

    private sealed record Fixture(
        AsyncFakeRepository<Person, long> Persons,
        Mock<IEmailVerificationService> EmailVerification,
        Person Person)
    {
        /// <summary>The waits the handler advised, as the <c>Retry-After</c> of its refusals.</summary>
        public RecordingRetryAfterAdvisor RetryAfter { get; } = new();

        public ResendVerificationEmailCommandHandler Handler(TimeSpan? cooldown = null) =>
            new(Persons, EmailVerification.Object,
                new AdminEmailOptions { Cooldown = cooldown ?? s_cooldown }, InMemoryAtomicWrites.Instance, RetryAfter);

        /// <summary>The command the controller would build for this fixture's person.</summary>
        public ResendVerificationEmailCommand Command() => new()
        {
            ActingPersonId = Person.PublicId,
            ActingRole = (int)Roles.SystemAdmin
        };
    }

    /// <summary>Seeds one person and returns what the handler is built from.</summary>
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

        return new Fixture(persons, SentLinks.Verification(), person);
    }

    [UnitFact]
    public async Task GivenUnverifiedPerson_WhenHandlingResendVerificationEmail_ThenVerificationEmailIsIssuedAndSent()
    {
        // Given a person whose address is not yet verified
        var fixture = await FixtureAsync();

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command());

        // Then — response
        Assert.True(output.Success);
        Assert.Empty(output.Errors);
        Assert.Contains(AuthMessages.VerificationEmailSent, output.Messages);

        // Then — UC-15 steps 3 to 5 (FR-EV-04), delegated to the service UC-06 built: the replacement, which
        // retires the links held with the new one (#405), and not the plain issue, which retires none
        fixture.EmailVerification.Verify(
            service => service.ReissueAndSendAsync(fixture.Person), Times.Once);
        fixture.EmailVerification.VerifyNoOtherCalls();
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

        // When
        await fixture.Handler().HandleAsync(fixture.Command());

        // Then the service, which retires and sends, is never asked
        fixture.EmailVerification.VerifyNoOtherCalls();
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
        fixture.EmailVerification.VerifyNoOtherCalls();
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
            service => service.ReissueAndSendAsync(fixture.Person), Times.Once);
    }

    // AF-15b and AF-15c (FR-PE-16): the resend is charged to the person's account-email budget — one
    // per cooldown, five a day — reserved before anything is retired or sent.

    [UnitFact]
    public async Task GivenASendReservedInsideTheCooldown_WhenHandlingResendVerificationEmail_ThenRefusedAndNothingRetiredOrSent()
    {
        // Given the person's own requests had an account email sent a minute ago
        var fixture = await FixtureAsync();
        fixture.Person.AccountEmailLastSentAt = s_now.AddMinutes(-1);

        // When
        var output = await fixture.Handler().HandleAsync(fixture.Command());

        // Then — refused, and the link the person already has still works: the service, which retires and
        // sends, is never asked
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.EmailSentRecently, output.Errors);
        fixture.EmailVerification.VerifyNoOtherCalls();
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
        fixture.EmailVerification.VerifyNoOtherCalls();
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
    public async Task GivenTheReplacementCouldNotBeStored_WhenHandlingResendVerificationEmail_ThenTheWritesErrorsAreTheAnswer()
    {
        // Given the service retired and mailed nothing and handed the failed write's errors back (#394, #405)
        var fixture = await FixtureAsync();
        fixture.EmailVerification
            .Setup(service => service.ReissueAndSendAsync(fixture.Person))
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
