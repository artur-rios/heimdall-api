using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Util.Hashing;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using FluentValidation;
using FluentValidation.Results;
using Moq;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for ResetPasswordCommandHandler (UC-13). Cover the main flow, AF-13a (expired),
// AF-13b (used), AF-13c (unknown), AF-13d (invalid input) and AF-13e (the account may no longer be
// acted on, answered as AF-13c), plus the decision the specification leaves open: every live token
// the person holds is consumed.
//
// The password is only ever observable through Hash.TextMatches, so that — not the byte array — is
// what these assert: the new password verifies, the old one no longer does.
public class ResetPasswordCommandHandlerTests
{
    private const string OldPassword = "0ld-Pa55word!";
    private const string NewPassword = "Str0ng-New-Pass!";

    private static readonly DateTime s_now = DateTime.UtcNow;

    private sealed record Fixture(
        AsyncFakeRepository<Person, long> Persons,
        AsyncFakeRepository<PasswordResetToken, long> Tokens,
        Person Person)
    {
        public ResetPasswordCommandHandler Handler(IValidator<ResetPasswordCommand>? validator = null) =>
            new(validator ?? PassingValidator(), Tokens, new InMemoryAtomicWrites { PasswordResetTokens = Tokens.Query() },
                InMemoryWriteTransactions.Instance);
    }

    private static IValidator<ResetPasswordCommand> PassingValidator()
    {
        var validator = new Mock<IValidator<ResetPasswordCommand>>();
        validator
            .Setup(v => v.ValidateAsync(It.IsAny<ResetPasswordCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult());

        return validator.Object;
    }

    /// <summary>
    ///     Seeds one person holding <paramref name="password" />, and returns the repositories the
    ///     handler is built from. Tokens are added per test, since which ones exist is the subject.
    /// </summary>
    private static async Task<Fixture> FixtureAsync(bool isDeleted = false, string password = OldPassword)
    {
        var persons = new AsyncFakeRepository<Person, long>();
        var person = new Person
        {
            PublicId = Guid.NewGuid(),
            Name = "person",
            Email = "person@test.local",
            PasswordHash = Hash.EncodeWithRandomSalt(password, out var salt, PasswordHashing.Configuration),
            Salt = salt,
            RoleId = (long)Roles.SystemAdmin,
            IsDeleted = isDeleted
        };

        await persons.CreateAsync(person); // assigns person.Id

        return new Fixture(persons, new AsyncFakeRepository<PasswordResetToken, long>(), person);
    }

    /// <summary>
    ///     Adds a token for a person. The <c>Person</c> navigation is set explicitly because
    ///     <see cref="AsyncFakeRepository{T, TKey}" /> is an in-memory list and resolves no <c>Include</c>.
    /// </summary>
    private static async Task<PasswordResetToken> TokenForAsync(
        AsyncFakeRepository<PasswordResetToken, long> tokens,
        Person person,
        string value,
        DateTime? expiresAt = null,
        bool used = false)
    {
        var token = new PasswordResetToken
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

    private static ResetPasswordCommand Command(string token, string password = NewPassword) =>
        new() { Token = token, NewPassword = password };

    [UnitFact]
    public async Task GivenLiveToken_WhenHandlingResetPassword_ThenPasswordIsReplaced()
    {
        // Given a person holding one unused, unexpired token
        var fixture = await FixtureAsync();
        await TokenForAsync(fixture.Tokens, fixture.Person, "live-token");

        // When
        var output = await fixture.Handler().HandleAsync(Command("live-token"));

        // Then — response
        Assert.True(output.Success);
        Assert.Empty(output.Errors);
        Assert.Contains(AuthMessages.PasswordResetSuccessful, output.Messages);

        // Then — the new password verifies and the old one no longer does (FR-PR-03)
        Assert.True(Hash.TextMatches(NewPassword, fixture.Person.PasswordHash, fixture.Person.Salt, PasswordHashing.Configuration));
        Assert.False(Hash.TextMatches(OldPassword, fixture.Person.PasswordHash, fixture.Person.Salt, PasswordHashing.Configuration));
    }

    [UnitFact]
    public async Task GivenLiveToken_WhenHandlingResetPassword_ThenSaltIsRegenerated()
    {
        // Given — UC-13 step 3 asks for a new random salt, not a re-use of the person's existing one
        var fixture = await FixtureAsync();
        var originalSalt = fixture.Person.Salt.ToArray();
        await TokenForAsync(fixture.Tokens, fixture.Person, "live-token");

        // When
        await fixture.Handler().HandleAsync(Command("live-token"));

        // Then
        Assert.NotEqual(originalSalt, fixture.Person.Salt);
    }

    [UnitFact]
    public async Task GivenLiveToken_WhenHandlingResetPassword_ThenUpdatedAtIsStamped()
    {
        // Given no database trigger maintains UpdatedAt — the handler does, as UC-08's does
        var fixture = await FixtureAsync();
        await TokenForAsync(fixture.Tokens, fixture.Person, "live-token");

        // When
        await fixture.Handler().HandleAsync(Command("live-token"));

        // Then
        Assert.True(fixture.Person.UpdatedAt >= s_now);
    }

    [UnitFact]
    public async Task GivenLiveToken_WhenHandlingResetPassword_ThenTokenIsConsumed()
    {
        // Given — UC-13 step 4
        var fixture = await FixtureAsync();
        var token = await TokenForAsync(fixture.Tokens, fixture.Person, "live-token");

        // When
        await fixture.Handler().HandleAsync(Command("live-token"));

        // Then
        Assert.True(token.Used);
    }

    [UnitFact]
    public async Task GivenSeveralLiveTokens_WhenHandlingResetPassword_ThenAllOfThemAreConsumed()
    {
        // Given someone who clicked "forgot password" twice, so UC-12 issued two working links. Once
        // one has changed the password, the other is a second chance to change it from a mailbox
        // that may be the reason the reset was needed.
        var fixture = await FixtureAsync();
        var used = await TokenForAsync(fixture.Tokens, fixture.Person, "first-token");
        var sibling = await TokenForAsync(fixture.Tokens, fixture.Person, "second-token");

        // When the second link is the one clicked
        var output = await fixture.Handler().HandleAsync(Command("second-token"));

        // Then
        Assert.True(output.Success);
        Assert.True(sibling.Used);
        Assert.True(used.Used);
    }

    [UnitFact]
    public async Task GivenTheOtherTokensCannotBeRetired_WhenHandlingResetPassword_ThenTheResetIsNotCommitted()
    {
        // Given two live links, and a store that fails when the one not clicked is retired (#427)
        var fixture = await FixtureAsync();
        await TokenForAsync(fixture.Tokens, fixture.Person, "first-token");
        await TokenForAsync(fixture.Tokens, fixture.Person, "second-token");
        var transactions = new InMemoryWriteTransactions();
        var atomicWrites = new InMemoryAtomicWrites
        {
            PasswordResetTokens = fixture.Tokens.Query(),
            OnPasswordResetTokenRetirement = () => throw new InvalidOperationException("The update was refused.")
        };
        var handler = new ResetPasswordCommandHandler(PassingValidator(), fixture.Tokens, atomicWrites, transactions);

        // When
        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.HandleAsync(Command("second-token")));

        // Then the failure is the reset's: retiring the other link is part of it, so its one transaction is
        // left to roll back, and the link and the password with it (the functional tests show the rollback)
        Assert.Equal(1, transactions.Begun);
        Assert.Equal(0, transactions.Committed);
        Assert.Equal(1, transactions.RolledBack);
    }

    [UnitFact]
    public async Task GivenSeveralLiveTokens_WhenHandlingResetPassword_ThenTheyAreRetiredInTheTransactionOfTheReset()
    {
        // Given two live links, and writes that record how many transactions had committed when the other
        // link was retired
        var fixture = await FixtureAsync();
        var sibling = await TokenForAsync(fixture.Tokens, fixture.Person, "first-token");
        await TokenForAsync(fixture.Tokens, fixture.Person, "second-token");
        var transactions = new InMemoryWriteTransactions();
        int? committedAtRetirement = null;
        var atomicWrites = new InMemoryAtomicWrites
        {
            PasswordResetTokens = fixture.Tokens.Query(),
            OnPasswordResetTokenRetirement = () => committedAtRetirement = transactions.Committed
        };
        var handler = new ResetPasswordCommandHandler(PassingValidator(), fixture.Tokens, atomicWrites, transactions);

        // When
        var output = await handler.HandleAsync(Command("second-token"));

        // Then the other link was retired before the reset's one transaction committed (#427)
        Assert.True(output.Success);
        Assert.True(sibling.Used);
        Assert.Equal(0, committedAtRetirement);
        Assert.Equal(1, transactions.Begun);
        Assert.Equal(1, transactions.Committed);
    }

    [UnitFact]
    public async Task GivenAnExpiredSiblingToken_WhenHandlingResetPassword_ThenItIsLeftAlone()
    {
        // Given a token already dead by AF-13a. Rewriting it would only make it report a different
        // reason for being dead.
        var fixture = await FixtureAsync();
        var expired = await TokenForAsync(
            fixture.Tokens, fixture.Person, "stale-token", s_now.AddHours(-1));
        await TokenForAsync(fixture.Tokens, fixture.Person, "live-token");

        // When
        await fixture.Handler().HandleAsync(Command("live-token"));

        // Then
        Assert.False(expired.Used);
    }

    [UnitFact]
    public async Task GivenAnotherPersonHoldsALiveToken_WhenHandlingResetPassword_ThenTheirTokenSurvives()
    {
        // Given the boundary of the invalidation rule: it must reach the person's own tokens and stop
        var fixture = await FixtureAsync();
        var other = new Person { Email = "other@test.local", RoleId = (long)Roles.SystemAdmin };
        await fixture.Persons.CreateAsync(other);
        var theirToken = await TokenForAsync(fixture.Tokens, other, "their-token");
        await TokenForAsync(fixture.Tokens, fixture.Person, "live-token");

        // When
        await fixture.Handler().HandleAsync(Command("live-token"));

        // Then
        Assert.False(theirToken.Used);
    }

    [UnitFact]
    public async Task GivenExpiredToken_WhenHandlingResetPassword_ThenReturnsTokenExpiredError()
    {
        // Given — AF-13a (FR-PR-04)
        var fixture = await FixtureAsync();
        await TokenForAsync(fixture.Tokens, fixture.Person, "stale-token", s_now.AddSeconds(-1));

        // When
        var output = await fixture.Handler().HandleAsync(Command("stale-token"));

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.TokenExpired, output.Errors);
        Assert.True(Hash.TextMatches(OldPassword, fixture.Person.PasswordHash, fixture.Person.Salt, PasswordHashing.Configuration));
    }

    [UnitFact]
    public async Task GivenUsedToken_WhenHandlingResetPassword_ThenReturnsTokenAlreadyUsedError()
    {
        // Given — AF-13b: a link that has already changed a password cannot change another
        var fixture = await FixtureAsync();
        await TokenForAsync(fixture.Tokens, fixture.Person, "spent-token", used: true);

        // When
        var output = await fixture.Handler().HandleAsync(Command("spent-token"));

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.TokenAlreadyUsed, output.Errors);
        Assert.True(Hash.TextMatches(OldPassword, fixture.Person.PasswordHash, fixture.Person.Salt, PasswordHashing.Configuration));
    }

    [UnitFact]
    public async Task GivenExpiredAndUsedToken_WhenHandlingResetPassword_ThenReturnsTokenExpiredError()
    {
        // Given both conditions at once. UC-13's main flow states the order — exists, not expired,
        // not used — so expiry is the reason reported.
        var fixture = await FixtureAsync();
        await TokenForAsync(fixture.Tokens, fixture.Person, "dead-token", s_now.AddHours(-1), used: true);

        // When
        var output = await fixture.Handler().HandleAsync(Command("dead-token"));

        // Then
        Assert.Contains(AuthMessages.TokenExpired, output.Errors);
        Assert.DoesNotContain(AuthMessages.TokenAlreadyUsed, output.Errors);
    }

    [UnitFact]
    public async Task GivenUnknownToken_WhenHandlingResetPassword_ThenReturnsInvalidTokenError()
    {
        // Given — AF-13c: nothing matches what the caller presented
        var fixture = await FixtureAsync();
        await TokenForAsync(fixture.Tokens, fixture.Person, "live-token");

        // When
        var output = await fixture.Handler().HandleAsync(Command("some-other-token"));

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.TokenInvalid, output.Errors);
        Assert.True(Hash.TextMatches(OldPassword, fixture.Person.PasswordHash, fixture.Person.Salt, PasswordHashing.Configuration));
    }

    [UnitFact]
    public async Task GivenTokenDifferingOnlyInCase_WhenHandlingResetPassword_ThenReturnsInvalidTokenError()
    {
        // Given — AF-13c. Emails are matched case-insensitively across this system; a token is not.
        // It is a random secret, and folding its case would throw away part of its alphabet.
        var fixture = await FixtureAsync();
        await TokenForAsync(fixture.Tokens, fixture.Person, "LiveToken");

        // When
        var output = await fixture.Handler().HandleAsync(Command("livetoken"));

        // Then
        Assert.Contains(AuthMessages.TokenInvalid, output.Errors);
    }

    [UnitFact]
    public async Task GivenInvalidInput_WhenHandlingResetPassword_ThenReturnsValidationErrorAndChangesNothing()
    {
        // Given the validator rejects the command (AF-13d) — the lookup must not happen at all
        var fixture = await FixtureAsync();
        var token = await TokenForAsync(fixture.Tokens, fixture.Person, "live-token");
        var validator = new Mock<IValidator<ResetPasswordCommand>>();
        validator
            .Setup(v => v.ValidateAsync(It.IsAny<ResetPasswordCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult([
                new ValidationFailure(nameof(ResetPasswordCommand.NewPassword), AuthMessages.PasswordTooShort)
            ]));

        // When
        var output = await fixture.Handler(validator.Object).HandleAsync(Command("live-token", "short"));

        // Then
        Assert.False(output.Success);
        Assert.Contains(AuthMessages.PasswordTooShort, output.Errors);
        Assert.DoesNotContain(AuthMessages.PasswordResetSuccessful, output.Messages);
        Assert.False(token.Used);
        Assert.True(Hash.TextMatches(OldPassword, fixture.Person.PasswordHash, fixture.Person.Salt, PasswordHashing.Configuration));
    }

    /// <summary>
    ///     Puts <paramref name="person" /> in one of the states UC-12's rule no longer admits
    ///     (<see cref="PasswordRecoveryEligibility" />), as if it changed after the link was mailed.
    /// </summary>
    internal static void MakeIneligible(Person person, string state)
    {
        switch (state)
        {
            case "deleted":
                person.IsDeleted = true;
                break;
            case "restricted":
                person.ProcessingRestrictedAt = s_now;
                break;
            case "anonymised":
                person.AnonymisedAt = s_now;
                break;
            case "user of a deleted scope":
                person.RoleId = (long)Roles.User;
                person.ScopeMembership = new ScopeUser
                {
                    ScopeId = 7,
                    Scope = new Scope { Id = 7, Name = "gone", IsDeleted = true }
                };
                break;
            case "scope admin without a live scope":
                person.RoleId = (long)Roles.ScopeAdmin;
                person.ScopeOwnerships =
                [
                    new ScopeOwner { ScopeId = 8, Scope = new Scope { Id = 8, Name = "gone", IsDeleted = true } }
                ];
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(state), state, null);
        }
    }

    [UnitTheory]
    [InlineData("deleted")]
    [InlineData("restricted")]
    [InlineData("anonymised")]
    [InlineData("user of a deleted scope")]
    [InlineData("scope admin without a live scope")]
    public async Task GivenAPersonNoLongerEligible_WhenHandlingResetPassword_ThenAnsweredAsAnUnknownTokenAndNothingChanges(
        string state)
    {
        // Given a link mailed while the person was eligible, and an account change since (AF-13e)
        var fixture = await FixtureAsync();
        var token = await TokenForAsync(fixture.Tokens, fixture.Person, "live-token");
        MakeIneligible(fixture.Person, state);
        var stamp = fixture.Person.SecurityStamp;
        var updatedAt = fixture.Person.UpdatedAt;

        // When
        var output = await fixture.Handler().HandleAsync(Command("live-token"));

        // Then — the answer an unknown token gets, word for word (AF-13c)
        var unknown = await fixture.Handler().HandleAsync(Command("never-issued"));
        Assert.False(output.Success);
        Assert.Equal(unknown.Errors, output.Errors);
        Assert.Equal([AuthMessages.TokenInvalid], output.Errors);

        // Then — the record and the token are as they were (NFR-24)
        Assert.True(Hash.TextMatches(OldPassword, fixture.Person.PasswordHash, fixture.Person.Salt, PasswordHashing.Configuration));
        Assert.Equal(stamp, fixture.Person.SecurityStamp);
        Assert.Equal(updatedAt, fixture.Person.UpdatedAt);
        Assert.False(token.Used);
    }

    [UnitFact]
    public async Task GivenAnExpiredTokenOfAPersonNoLongerEligible_WhenHandlingResetPassword_ThenAnsweredAsAnUnknownToken()
    {
        // Given — the account is checked before the token's own state, so it says nothing more
        var fixture = await FixtureAsync(isDeleted: true);
        await TokenForAsync(fixture.Tokens, fixture.Person, "old-token", expiresAt: s_now.AddMinutes(-5));

        // When
        var output = await fixture.Handler().HandleAsync(Command("old-token"));

        // Then
        Assert.Equal([AuthMessages.TokenInvalid], output.Errors);
    }

    [UnitFact]
    public async Task GivenAUserOfALiveScope_WhenHandlingResetPassword_ThenPasswordIsReplaced()
    {
        // Given the eligible counterpart of the scope cases above
        var fixture = await FixtureAsync();
        fixture.Person.RoleId = (long)Roles.User;
        fixture.Person.ScopeMembership = new ScopeUser
        {
            ScopeId = 7,
            Scope = new Scope { Id = 7, Name = "live", IsDeleted = false }
        };
        await TokenForAsync(fixture.Tokens, fixture.Person, "live-token");

        // When
        var output = await fixture.Handler().HandleAsync(Command("live-token"));

        // Then
        Assert.True(output.Success);
        Assert.True(Hash.TextMatches(NewPassword, fixture.Person.PasswordHash, fixture.Person.Salt, PasswordHashing.Configuration));
    }

    // FR-AU-11: the reset revokes every token issued before it.

    [UnitFact]
    public async Task GivenLiveToken_WhenHandlingResetPassword_ThenTheSecurityStampIsReplaced()
    {
        // Given
        var fixture = await FixtureAsync();
        await TokenForAsync(fixture.Tokens, fixture.Person, "stamp-token");
        var stamp = fixture.Person.SecurityStamp;

        // When
        var output = await fixture.Handler().HandleAsync(Command("stamp-token"));

        // Then
        Assert.True(output.Success);
        Assert.NotEqual(stamp, fixture.Person.SecurityStamp);
    }

    [UnitFact]
    public async Task GivenExpiredToken_WhenHandlingResetPassword_ThenTheSecurityStampIsKept()
    {
        // Given — a refused reset changes no credential, so it revokes nothing
        var fixture = await FixtureAsync();
        await TokenForAsync(fixture.Tokens, fixture.Person, "stale-token", expiresAt: s_now.AddMinutes(-1));
        var stamp = fixture.Person.SecurityStamp;

        // When
        var output = await fixture.Handler().HandleAsync(Command("stale-token"));

        // Then
        Assert.False(output.Success);
        Assert.Equal(stamp, fixture.Person.SecurityStamp);
    }

    [UnitFact]
    public async Task GivenLiveToken_WhenHandlingResetPassword_ThenTheStampIsReplacedByTheWriteThatSetsThePassword()
    {
        // Given writes that record the stamp as the new password is about to be written
        var fixture = await FixtureAsync();
        await TokenForAsync(fixture.Tokens, fixture.Person, "race-token");
        var original = fixture.Person.SecurityStamp;
        Guid? beforeTheWrite = null;

        var atomicWrites = new InMemoryAtomicWrites
        {
            PasswordResetTokens = fixture.Tokens.Query(),
            OnPasswordWrite = person => beforeTheWrite = person.SecurityStamp
        };

        var handler = new ResetPasswordCommandHandler(
            PassingValidator(), fixture.Tokens, atomicWrites, InMemoryWriteTransactions.Instance);

        // When
        var output = await handler.HandleAsync(Command("race-token"));

        // Then — nothing rotated it before (FR-PR-08: a refused write leaves it alone), and the
        // write that set the password replaced it (FR-AU-11)
        Assert.True(output.Success);
        Assert.Equal(original, beforeTheWrite);
        Assert.NotEqual(original, fixture.Person.SecurityStamp);
    }

    [UnitTheory]
    [InlineData("deleted")]
    [InlineData("restricted")]
    [InlineData("anonymised")]
    public async Task GivenAnAccountChangeLandingBeforeTheWrite_WhenHandlingResetPassword_ThenInvalidTokenAndThePersonIsUnchanged(
        string state)
    {
        // Given the person eligible when the token is found, and changed before the write
        var fixture = await FixtureAsync();
        var sibling = await TokenForAsync(fixture.Tokens, fixture.Person, "other-token");
        await TokenForAsync(fixture.Tokens, fixture.Person, "race-token");
        var stamp = fixture.Person.SecurityStamp;

        var atomicWrites = new InMemoryAtomicWrites
        {
            PasswordResetTokens = fixture.Tokens.Query(),
            BeforeConditionalWrite = person => MakeIneligible(person, state)
        };

        var handler = new ResetPasswordCommandHandler(
            PassingValidator(), fixture.Tokens, atomicWrites, InMemoryWriteTransactions.Instance);

        // When
        var output = await handler.HandleAsync(Command("race-token"));

        // Then — answered as AF-13e, and the record keeps its password and its stamp (NFR-24)
        Assert.Equal([AuthMessages.TokenInvalid], output.Errors);
        Assert.True(Hash.TextMatches(OldPassword, fixture.Person.PasswordHash, fixture.Person.Salt, PasswordHashing.Configuration));
        Assert.Equal(stamp, fixture.Person.SecurityStamp);

        // Then — no password changed, so the person's other link is left as it was
        Assert.False(sibling.Used);
    }
}
