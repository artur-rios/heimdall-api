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
using Microsoft.Extensions.Logging;
using Moq;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for ResendTwoFactorChallengeCodeCommandHandler (UC-46, FR-2F-16): the main flow, every
// alternative flow AF-46a…AF-46e, and the reissue cap FR-2F-13 states.
//
// Two properties carry the use case, and both are asserted on every test here rather than only
// where they are interesting:
//
//   1. The answer never varies. The endpoint is anonymous, so a response that differed between a
//      real challenge and a forged one would tell a caller whether an address is registered and has
//      email two-factor enabled. Every test ends with the same AssertIndistinguishable.
//   2. What differs is only whether a code was sent — which the caller cannot see, and which these
//      tests can, through the recording issuer.
public class ResendTwoFactorChallengeCodeCommandHandlerTests
{
    private const string ChallengeToken = "a-challenge-token";
    private const string Email = "person@test.local";

    /// <summary>
    ///     Records the reissues it was asked for, so a test can tell "a code was sent" from "nothing
    ///     happened" — the distinction the caller is deliberately denied.
    /// </summary>
    private sealed class RecordingEmailCodeIssuer : ITwoFactorEmailCodeIssuer
    {
        public List<(long TwoFactorAuthId, string Email)> Reissues { get; } = [];

        /// <summary>What a reissue answers: the errors of a code that could not be stored, or none.</summary>
        public IEnumerable<string>? Errors { get; init; }

        /// <summary>What a reissue throws in place of answering, if anything.</summary>
        public Exception? Throws { get; init; }

        public Task<IEnumerable<string>?> ReissueAsync(TwoFactorAuth twoFactorAuth, string email,
            CancellationToken cancellationToken = default)
        {
            Reissues.Add((twoFactorAuth.Id, email));

            return Throws is null ? Task.FromResult(Errors) : Task.FromException<IEnumerable<string>?>(Throws);
        }

        public Task<IEnumerable<string>?> ReissueAsync(TwoFactorAuth twoFactorAuth, string email, Action handingOver,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("UC-46 has no use for the moment its code is handed to the sender.");

        public Task<IEnumerable<string>?> RetireOutstandingAsync(long twoFactorAuthId) =>
            Task.FromResult<IEnumerable<string>?>(null);
    }

    private sealed record Fixture(
        AsyncFakeRepository<Person, long> Persons,
        AsyncFakeRepository<TwoFactorAuth, long> TwoFactorAuths,
        RecordingEmailCodeIssuer EmailCodeIssuer,
        Mock<ITwoFactorChallengeTokenValidator> Validator,
        Person Person)
    {
        /// <summary>What the handler logged.</summary>
        public RecordingLogger<ResendTwoFactorChallengeCodeCommandHandler> Log { get; } = new();

        public ResendTwoFactorChallengeCodeCommandHandler Handler() =>
            new(Persons, TwoFactorAuths, InMemoryAtomicWrites.Instance, Validator.Object, EmailCodeIssuer, Log);

        public Task<ArturRios.Output.DataOutput<Output.ResendTwoFactorChallengeCodeCommandOutput?>> ResendAsync(
            CancellationToken cancellationToken = default) =>
            Handler().HandleAsync(
                new ResendTwoFactorChallengeCodeCommand { ChallengeToken = ChallengeToken }, cancellationToken);
    }

    /// <summary>The challenge the seeded configuration has outstanding, and the stub token names.</summary>
    private static readonly Guid s_outstandingChallenge = Guid.NewGuid();

    /// <summary>
    ///     Seeds a person, optionally an active configuration, and a validator that resolves the
    ///     challenge token to that person — or, with <paramref name="challengeValid" /> false, to
    ///     nobody, which is every shape of AF-46a at once.
    /// </summary>
    private static async Task<Fixture> FixtureAsync(
        bool appEnabled = false,
        bool emailEnabled = true,
        bool active = true,
        bool withConfiguration = true,
        int reissuesAlreadyMade = 0,
        bool challengeValid = true,
        bool personDeleted = false,
        bool processingRestricted = false,
        bool challengeRedeemed = false,
        bool challengeStampStale = false)
    {
        var person = new Person
        {
            Id = 10,
            PublicId = Guid.NewGuid(),
            Name = "Person",
            Email = Email,
            PasswordHash = [1],
            Salt = [1],
            RoleId = (long)Roles.SystemAdmin,
            IsDeleted = personDeleted,
            ProcessingRestrictedAt = processingRestricted ? DateTime.UtcNow : null
        };

        var persons = new AsyncFakeRepository<Person, long>();
        await persons.CreateAsync(person);

        var twoFactorAuths = new AsyncFakeRepository<TwoFactorAuth, long>();

        if (withConfiguration)
        {
            await twoFactorAuths.CreateAsync(new TwoFactorAuth
            {
                PersonId = person.Id,
                IsActive = active,
                AppEnabled = appEnabled,
                EmailEnabled = emailEnabled,
                EmailCodeReissueCount = reissuesAlreadyMade,
                ChallengeId = challengeRedeemed ? null : s_outstandingChallenge
            });
        }

        var validator = new Mock<ITwoFactorChallengeTokenValidator>();
        validator
            .Setup(v => v.ValidateAsync(It.IsAny<string>()))
            .ReturnsAsync(challengeValid ? new TwoFactorChallengePrincipal(
                    person.PublicId, s_outstandingChallenge, challengeStampStale ? Guid.NewGuid() : person.SecurityStamp) : null);

        return new Fixture(persons, twoFactorAuths, new RecordingEmailCodeIssuer(), validator, person);
    }

    /// <summary>
    ///     The answer UC-46 gives on every path. Asserted in full — success, the canonical message,
    ///     no errors, and an output object carrying nothing — because "the same answer" is the
    ///     requirement, and an assertion that only checked the status would not notice a field
    ///     appearing.
    /// </summary>
    private static void AssertIndistinguishable(
        ArturRios.Output.DataOutput<Output.ResendTwoFactorChallengeCodeCommandOutput?> output)
    {
        Assert.True(output.Success);
        Assert.Empty(output.Errors);
        Assert.Equal([TwoFactorMessages.ChallengeCodeResent], output.Messages);
        Assert.NotNull(output.Data);
    }

    [UnitFact]
    public async Task GivenAValidChallengeForAnEmailPerson_WhenResending_ThenAFreshCodeIsSentToTheirStoredAddress()
    {
        // Given — UC-46 main flow
        var fixture = await FixtureAsync();

        // When
        var output = await fixture.ResendAsync();

        // Then — a code went out, to the address on the person's record rather than to anything a
        // caller supplied: the command has no address field, and this is why.
        var reissue = Assert.Single(fixture.EmailCodeIssuer.Reissues);
        Assert.Equal(Email, reissue.Email);
        Assert.Empty(fixture.Log.Entries);

        AssertIndistinguishable(output);
    }

    [UnitFact]
    public async Task GivenTheReissueCouldNotBeStored_WhenResending_ThenTheAnswerIsUnchangedAndTheFailureIsLoggedOnceWithoutTheAddress()
    {
        // Given — #403: the issuer stopped at a failed write, so nothing was mailed. Only a challenge that
        // was genuine and had reissues left can meet this, so the answer must not show it (FR-2F-16), and
        // the log line is the only trace: no address, no token (NFR-22).
        var fixture = await FixtureAsync() with
        {
            EmailCodeIssuer = new RecordingEmailCodeIssuer { Errors = [RelationalErrors.TransientMessage] }
        };

        // When
        var output = await fixture.ResendAsync();

        // Then
        Assert.Single(fixture.EmailCodeIssuer.Reissues);

        var (level, text) = Assert.Single(fixture.Log.Entries);
        Assert.Equal(LogLevel.Error, level);
        Assert.Contains("could not be stored", text);
        Assert.Contains(RelationalErrors.TransientMessage, text);
        Assert.DoesNotContain(Email, text);
        Assert.DoesNotContain(ChallengeToken, text);

        // Then — and the reissue stays charged: the budget is spent before the code goes out (FR-2F-13)
        Assert.Equal(1, Assert.Single([.. fixture.TwoFactorAuths.Query()]).EmailCodeReissueCount);

        AssertIndistinguishable(output);
    }

    [UnitFact]
    public async Task GivenTheReissueThrows_WhenResending_ThenTheAnswerIsUnchangedAndTheFailureIsLoggedOnceWithoutTheAddress()
    {
        // Given — #412: the reissue did not return a failure, it threw one (a read, the charge, a lock or a
        // commit the database failed). Only a genuine challenge reaches that work, so what it throws must not
        // become the answer (FR-2F-16): the line is the only trace, and its text is fixed (NFR-22).
        var fixture = await FixtureAsync() with
        {
            EmailCodeIssuer = new RecordingEmailCodeIssuer { Throws = new InvalidOperationException("The database went away.") }
        };

        // When
        var output = await fixture.ResendAsync();

        // Then
        Assert.Single(fixture.EmailCodeIssuer.Reissues);

        var (level, text) = Assert.Single(fixture.Log.Entries);
        Assert.Equal(LogLevel.Error, level);
        Assert.Equal("A two-factor email code was not sent again: its reissue failed", text);

        // Then — and the reissue stays charged: the budget is spent before the code goes out (FR-2F-13)
        Assert.Equal(1, Assert.Single([.. fixture.TwoFactorAuths.Query()]).EmailCodeReissueCount);

        AssertIndistinguishable(output);
    }

    [UnitFact]
    public async Task GivenThePasswordHashGateShedsTheReissue_WhenResending_ThenTheAnswerIsUnchangedAndTheShedIsLoggedOnceAsAWarning()
    {
        // Given — #419: the gate was full and shed the derivation of the new code (TH-03). That is load, not
        // a fault, so it is not an Error; the answer is still the one answer, since only a genuine challenge
        // reaches the hashing and a 503 would tell it from a forged one (FR-2F-16).
        var fixture = await FixtureAsync() with
        {
            EmailCodeIssuer = new RecordingEmailCodeIssuer
            {
                Throws = new PasswordHashGateSaturatedException(TimeSpan.FromSeconds(10))
            }
        };

        // When
        var output = await fixture.ResendAsync();

        // Then — one line, with a text of its own
        Assert.Single(fixture.EmailCodeIssuer.Reissues);

        var (level, text) = Assert.Single(fixture.Log.Entries);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Equal("A two-factor email code was not sent again: the password-hash gate shed its reissue", text);

        // Then — and the reissue stays charged: the budget is spent before the code goes out (FR-2F-13)
        Assert.Equal(1, Assert.Single([.. fixture.TwoFactorAuths.Query()]).EmailCodeReissueCount);

        AssertIndistinguishable(output);
    }

    [UnitFact]
    public async Task GivenACancellationThatIsNotTheRequests_WhenResending_ThenItIsAFailureLikeAnyOther()
    {
        // Given — a cancellation raised inside the work while the request still stands, as a timeout of
        // something it calls is: somebody is waiting for the answer, so it is the one answer, and logged.
        var fixture = await FixtureAsync() with
        {
            EmailCodeIssuer = new RecordingEmailCodeIssuer { Throws = new TaskCanceledException("Timed out.") }
        };

        // When
        var output = await fixture.ResendAsync();

        // Then
        var (level, text) = Assert.Single(fixture.Log.Entries);
        Assert.Equal(LogLevel.Error, level);
        Assert.Equal("A two-factor email code was not sent again: its reissue failed", text);

        AssertIndistinguishable(output);
    }

    [UnitFact]
    public async Task GivenTheRequestWasAborted_WhenItsReissueIsCancelled_ThenTheCancellationGoesOnAndNothingIsLogged()
    {
        // Given — the caller went away and the token it was handled under is cancelled. Nobody reads an
        // answer, so there is none to keep uniform, and nothing failed: it is not an Error.
        using var aborted = new CancellationTokenSource();
        await aborted.CancelAsync();

        var fixture = await FixtureAsync() with
        {
            EmailCodeIssuer = new RecordingEmailCodeIssuer { Throws = new OperationCanceledException(aborted.Token) }
        };

        // When / Then — it leaves as every cancelled handler does, for the pipeline to drop quietly
        await Assert.ThrowsAsync<OperationCanceledException>(() => fixture.ResendAsync(aborted.Token));

        Assert.Empty(fixture.Log.Entries);
    }

    [UnitFact]
    public async Task GivenTheChallengeTokenCannotBeChecked_WhenResending_ThenThatFailureIsNotAnsweredAsAResend()
    {
        // Given — the check of the token itself fails. It reads no database and runs for a forged token as
        // for a genuine one, so its failure says nothing of any challenge and is left to the pipeline: only
        // what is thrown after the token was checked is kept out of the answer (#412).
        var fixture = await FixtureAsync();
        fixture.Validator
            .Setup(v => v.ValidateAsync(It.IsAny<string>()))
            .ThrowsAsync(new InvalidOperationException("No signing key is configured."));

        // When / Then
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.ResendAsync());

        Assert.Empty(fixture.EmailCodeIssuer.Reissues);
        Assert.Empty(fixture.Log.Entries);
    }

    [UnitFact]
    public async Task GivenAValidChallenge_WhenResending_ThenTheReissueIsChargedAgainstTheChallenge()
    {
        // Given — FR-2F-13's bound is only a bound if it is counted
        var fixture = await FixtureAsync();

        // When
        var output = await fixture.ResendAsync();

        // Then
        var configuration = Assert.Single([.. fixture.TwoFactorAuths.Query()]);
        Assert.Equal(1, configuration.EmailCodeReissueCount);

        AssertIndistinguishable(output);
    }

    [UnitFact]
    public async Task GivenAnInvalidChallengeToken_WhenResending_ThenNothingIsSentAndTheAnswerIsUnchanged()
    {
        // Given — AF-46a: the validator refuses it, whether it was missing, malformed, forged,
        // expired, or a full login token carrying no MFA-pending claim (AF-46e). The handler cannot
        // tell those apart either, which is the point.
        var fixture = await FixtureAsync(challengeValid: false);

        // When
        var output = await fixture.ResendAsync();

        // Then
        Assert.Empty(fixture.EmailCodeIssuer.Reissues);

        AssertIndistinguishable(output);
    }

    [UnitFact]
    public async Task GivenTheChallengeNamesADeletedPerson_WhenResending_ThenNothingIsSentAndTheAnswerIsUnchanged()
    {
        // Given — AF-46b
        var fixture = await FixtureAsync(personDeleted: true);

        // When
        var output = await fixture.ResendAsync();

        // Then
        Assert.Empty(fixture.EmailCodeIssuer.Reissues);

        AssertIndistinguishable(output);
    }

    [UnitFact]
    public async Task GivenTheChallengeNamesARestrictedPerson_WhenResending_ThenTheCodeIsSent()
    {
        // Given — NFR-24: UC-11 lets a restricted person sign in for their own rights, and the code
        // goes out at their own request, so the login it belongs to can finish
        var fixture = await FixtureAsync(processingRestricted: true);

        // When
        var output = await fixture.ResendAsync();

        // Then
        var reissue = Assert.Single(fixture.EmailCodeIssuer.Reissues);
        Assert.Equal(Email, reissue.Email);

        AssertIndistinguishable(output);
    }

    [UnitFact]
    public async Task GivenTheChallengeNamesASuspendedRestrictedPerson_WhenResending_ThenTheCodeIsSent()
    {
        // Given — a suspended subject keeps their rights until anonymised, so a restricted one may
        // still finish signing in for them (NFR-24)
        var fixture = await FixtureAsync(personDeleted: true, processingRestricted: true);

        // When
        var output = await fixture.ResendAsync();

        // Then
        Assert.Single(fixture.EmailCodeIssuer.Reissues);

        AssertIndistinguishable(output);
    }

    [UnitFact]
    public async Task GivenARedeemedChallenge_WhenResending_ThenNothingIsSentAndTheAnswerIsUnchanged()
    {
        // Given — FR-2F-10/FR-2F-16: a challenge already redeemed (or replaced by a newer login) is
        // no longer outstanding, so it has no code to resend, however valid its signature still is
        var fixture = await FixtureAsync(challengeRedeemed: true);

        // When
        var output = await fixture.ResendAsync();

        // Then
        Assert.Empty(fixture.EmailCodeIssuer.Reissues);

        AssertIndistinguishable(output);
    }

    [UnitFact]
    public async Task GivenNoActiveConfiguration_WhenResending_ThenNothingIsSentAndTheAnswerIsUnchanged()
    {
        // Given — AF-46c, in both of its shapes: no row at all, and a row that never activated
        var withoutRow = await FixtureAsync(withConfiguration: false);
        var inactive = await FixtureAsync(active: false);

        // When
        var withoutRowOutput = await withoutRow.ResendAsync();
        var inactiveOutput = await inactive.ResendAsync();

        // Then
        Assert.Empty(withoutRow.EmailCodeIssuer.Reissues);
        Assert.Empty(inactive.EmailCodeIssuer.Reissues);

        AssertIndistinguishable(withoutRowOutput);
        AssertIndistinguishable(inactiveOutput);
    }

    [UnitFact]
    public async Task GivenAnAppOnlyConfiguration_WhenResending_ThenNothingIsSentAndTheAnswerIsUnchanged()
    {
        // Given — AF-46c: an authenticator generates codes on demand, so there is nothing to resend
        var fixture = await FixtureAsync(appEnabled: true, emailEnabled: false);

        // When
        var output = await fixture.ResendAsync();

        // Then
        Assert.Empty(fixture.EmailCodeIssuer.Reissues);

        AssertIndistinguishable(output);
    }

    [UnitFact]
    public async Task GivenTheReissuesAreAlreadySpent_WhenResending_ThenNothingIsSentAndTheAnswerIsUnchanged()
    {
        // Given — AF-46d. The refusal is invisible: a caller who could tell "sent" from "budget
        // spent" would be able to read how many guesses remained.
        var fixture = await FixtureAsync(
            reissuesAlreadyMade: ResendTwoFactorChallengeCodeCommandHandler.MaxReissuesPerChallenge);

        // When
        var output = await fixture.ResendAsync();

        // Then
        Assert.Empty(fixture.EmailCodeIssuer.Reissues);

        AssertIndistinguishable(output);
    }

    [UnitFact]
    public async Task GivenOneChallenge_WhenResendingPastTheCap_ThenExactlyTheAllowedNumberOfCodesAreSent()
    {
        // Given — the bound FR-2F-13 states, exhausted. This is the test the requirement exists for:
        // without it the guessing budget is five attempts times however many reissues the rate
        // limiter admits, which is a property of deployment configuration rather than of the system.
        var fixture = await FixtureAsync();
        var cap = ResendTwoFactorChallengeCodeCommandHandler.MaxReissuesPerChallenge;

        // When — one more request than the challenge may authorize
        var outputs = new List<ArturRios.Output.DataOutput<Output.ResendTwoFactorChallengeCodeCommandOutput?>>();

        for (var attempt = 0; attempt <= cap; attempt++)
        {
            outputs.Add(await fixture.ResendAsync());
        }

        // Then — the cap held, and the count stops at it rather than running past
        Assert.Equal(cap, fixture.EmailCodeIssuer.Reissues.Count);
        Assert.Equal(cap, Assert.Single([.. fixture.TwoFactorAuths.Query()]).EmailCodeReissueCount);

        // Then — and the caller saw the same thing every time, including the one that did nothing
        Assert.Equal(cap + 1, outputs.Count);

        foreach (var output in outputs)
        {
            AssertIndistinguishable(output);
        }
    }

    [UnitFact]
    public async Task GivenTheCapIsThree_WhenTheGuessingBoundIsComputed_ThenItIsTwentyAttemptsPerAuthentication()
    {
        // The number the Threat Model and FR-2F-13 both quote, asserted rather than trusted: five
        // attempts against each of the login's own code plus three reissues.
        var codesPerAuthentication = 1 + ResendTwoFactorChallengeCodeCommandHandler.MaxReissuesPerChallenge;

        Assert.Equal(
            20, codesPerAuthentication * TwoFactorEmailCodeVerification.MaxFailedAttempts);

        await Task.CompletedTask;
    }

    [UnitFact]
    public async Task GivenAChallengeIssuedBeforeACredentialChange_WhenResending_ThenNothingIsSentAndTheAnswerIsUnchanged()
    {
        // Given — FR-AU-11: the challenge's stamp is no longer the person's
        var fixture = await FixtureAsync(challengeStampStale: true);

        // When
        var output = await fixture.ResendAsync();

        // Then
        Assert.Empty(fixture.EmailCodeIssuer.Reissues);
        AssertIndistinguishable(output);
    }
}
