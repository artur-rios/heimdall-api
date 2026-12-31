using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Output;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for PendingRegistrationConfirmer (UC-47 confirmation, reached through UC-14). Each test
// asserts the outcome and what exists afterwards: the outcome says why, the rows say whether anything
// was created that should not have been.
public class PendingRegistrationConfirmerTests
{
    private const string Email = "new@test.local";
    private const string Password = "Str0ng-Confirm-Pass!";

    // A person store whose create fails as the database does when the per-scope unique index refuses the
    // insert; everything else is the fake. The explicit implementation is what the confirmer's
    // IAsyncRepository dependency reaches.
    private sealed class UniqueViolationPersonRepository
        : AsyncFakeRepository<Person, long>, IAsyncRepository<Person, long>
    {
        public List<Person> Attempted { get; } = [];

        Task<DataOutput<long>> IAsyncRepository<Person, long>.CreateAsync(
            Person entity, CancellationToken cancellationToken)
        {
            Attempted.Add(entity);
            return Task.FromResult(DataOutput<long>.New.WithError(RelationalErrors.UniqueViolationMessage));
        }
    }

    // A pending-registration store whose delete fails as EF does when the row it re-read was deleted by a
    // concurrent request first: the repository reports that as the concurrency message.
    private sealed class ConcurrentlyClaimedPendingRepository
        : AsyncFakeRepository<PendingRegistration, long>, IAsyncRepository<PendingRegistration, long>
    {
        Task<DataOutput<IEnumerable<long>>> IAsyncRepository<PendingRegistration, long>.DeleteRangeAsync(
            IEnumerable<long> ids, CancellationToken cancellationToken) =>
            Task.FromResult(DataOutput<IEnumerable<long>>.New.WithError(RelationalErrors.ConcurrencyMessage));
    }

    // A pending-registration store whose delete fails as it does when the database is unavailable;
    // reading, creating and updating are the fake's.
    private sealed class FailingDeletePendingRepository
        : AsyncFakeRepository<PendingRegistration, long>, IAsyncRepository<PendingRegistration, long>
    {
        Task<DataOutput<IEnumerable<long>>> IAsyncRepository<PendingRegistration, long>.DeleteRangeAsync(
            IEnumerable<long> ids, CancellationToken cancellationToken) =>
            Task.FromResult(DataOutput<IEnumerable<long>>.New.WithError("The delete was refused."));
    }

    // A pending-registration store whose first delete -- the claim -- succeeds and whose later ones fail, as the
    // database does when it goes away between the confirmation and the clean-up; or throw, when told to.
    private sealed class FailingCleanUpPendingRepository(bool throws = false)
        : AsyncFakeRepository<PendingRegistration, long>, IAsyncRepository<PendingRegistration, long>
    {
        private int _deletes;

        Task<DataOutput<IEnumerable<long>>> IAsyncRepository<PendingRegistration, long>.DeleteRangeAsync(
            IEnumerable<long> ids, CancellationToken cancellationToken)
        {
            if (_deletes++ == 0)
            {
                return DeleteRangeAsync(ids, cancellationToken);
            }

            return throws
                ? throw new InvalidOperationException("The connection was lost.")
                : Task.FromResult(DataOutput<IEnumerable<long>>.New.WithError("The delete was refused."));
        }
    }

    private sealed class Fixture
    {
        public AsyncFakeRepository<Scope, long> Scopes { get; } = new();
        public AsyncFakeRepository<Person, long> Persons { get; } = new();
        public AsyncFakeRepository<GoogleUser, long> GoogleUsers { get; } = new();
        public AsyncFakeRepository<PendingRegistration, long> Pending { get; } = new();

        // One per fixture, so the charges a test counts are its own.
        public InMemoryAtomicWrites AtomicWrites { get; } = new();

        // One per fixture too, so a test can count what was committed.
        public InMemoryWriteTransactions Transactions { get; } = new();

        // What was locked, and what another request does while the confirmation waits for the lock.
        public InMemoryInvariantLocks Locks { get; init; } = new();

        public PendingRegistrationConfirmer Confirmer(
            IAsyncRepository<Person, long>? personWriter = null,
            IAsyncReadOnlyRepository<PendingRegistration, long>? pendingReader = null,
            IAsyncRepository<PendingRegistration, long>? pendingWriter = null,
            ILogger<PendingRegistrationConfirmer>? logger = null) =>
            new(pendingReader ?? Pending, pendingWriter ?? Pending, Persons, GoogleUsers,
                personWriter ?? Persons, AtomicWrites, Transactions,
                logger ?? NullLogger<PendingRegistrationConfirmer>.Instance, NoCustomerLimits.Instance, Scopes, Locks);

        public async Task<Scope> ScopeAsync(bool open = true, bool isDeleted = false)
        {
            var scope = new Scope
            {
                PublicId = Guid.NewGuid(),
                Name = $"scope-{Guid.NewGuid():N}",
                RegistrationMode = open ? RegistrationModes.OpenWithoutInvites : RegistrationModes.Closed,
                IsDeleted = isDeleted
            };
            await Scopes.CreateAsync(scope);
            return scope;
        }

        public async Task<string> PendingAsync(
            Scope scope, TimeSpan? lifetime = null, string email = Email,
            AsyncFakeRepository<PendingRegistration, long>? into = null, string? token = null,
            int failedAttempts = 0)
        {
            token ??= SingleUseToken.New();
            var (hash, salt) = await PasswordHashGate.Shared.EncodeWithRandomSaltAsync(Password);
            await (into ?? Pending).CreateAsync(new PendingRegistration
            {
                ScopeId = scope.Id,
                Scope = scope,
                Name = "New Person",
                Email = email,
                PasswordHash = hash,
                Salt = salt,
                TokenHash = SingleUseTokenHash.Of(token),
                ExpiresAt = DateTime.UtcNow.Add(lifetime ?? TimeSpan.FromHours(1)),
                CreatedAt = DateTime.UtcNow,
                FailedAttempts = failedAttempts
            });
            return token;
        }

        public List<Person> People() => [.. Persons.Query()];
        public List<PendingRegistration> Waiting() => [.. Pending.Query()];
    }

    private static Task<PendingRegistrationConfirmation> ConfirmAsync(
        PendingRegistrationConfirmer confirmer, string token, string? password = Password) =>
        confirmer.ConfirmAsync(SingleUseTokenHash.Of(token), password, DateTime.UtcNow);

    [UnitFact]
    public async Task GivenAValidPendingToken_WhenConfirming_ThenAVerifiedUserIsCreatedAndThePendingRowRemoved()
    {
        var fixture = new Fixture();
        var scope = await fixture.ScopeAsync();
        var token = await fixture.PendingAsync(scope);

        var result = await ConfirmAsync(fixture.Confirmer(), token);

        Assert.Equal(PendingRegistrationOutcome.Confirmed, result.Outcome);
        var person = Assert.Single(fixture.People());
        Assert.Equal((long)Roles.User, person.RoleId);
        Assert.True(person.EmailVerified);
        Assert.Equal("New Person", person.Name);
        Assert.Equal(Email, person.Email);
        Assert.True(await PasswordHashGate.Shared.TextMatchesAsync(Password, person.PasswordHash, person.Salt));
        Assert.Equal(scope.Id, person.ScopeId);
        Assert.Equal(scope.Id, person.ScopeMembership!.ScopeId);
        Assert.NotNull(person.BasisRecordedAt);
        Assert.Empty(fixture.Waiting());
        Assert.Equal(1, fixture.Transactions.Committed);
    }

    [UnitFact]
    public async Task GivenTwoPendingRowsForTheAddress_WhenOneIsConfirmed_ThenTheOtherIsRemovedToo()
    {
        var fixture = new Fixture();
        var scope = await fixture.ScopeAsync();
        var first = await fixture.PendingAsync(scope);
        await fixture.PendingAsync(scope, email: Email.ToUpperInvariant());
        var unrelated = await fixture.PendingAsync(scope, email: "someone@test.local");

        var result = await ConfirmAsync(fixture.Confirmer(), first);

        Assert.Equal(PendingRegistrationOutcome.Confirmed, result.Outcome);
        Assert.Single(fixture.People());
        var remaining = Assert.Single(fixture.Waiting());
        Assert.Equal(SingleUseTokenHash.Of(unrelated), remaining.TokenHash);
    }

    [UnitFact]
    public async Task GivenAnUnknownToken_WhenConfirming_ThenNotFound()
    {
        var fixture = new Fixture();
        var scope = await fixture.ScopeAsync();
        await fixture.PendingAsync(scope);

        var result = await ConfirmAsync(fixture.Confirmer(), SingleUseToken.New());

        Assert.Equal(PendingRegistrationOutcome.NotFound, result.Outcome);
        Assert.Empty(fixture.People());
        Assert.Single(fixture.Waiting());
    }

    [UnitFact]
    public async Task GivenAnExpiredPendingToken_WhenConfirming_ThenExpiredAndNoPerson()
    {
        var fixture = new Fixture();
        var scope = await fixture.ScopeAsync();
        var token = await fixture.PendingAsync(scope, TimeSpan.FromMinutes(-1));

        var result = await ConfirmAsync(fixture.Confirmer(), token);

        Assert.Equal(PendingRegistrationOutcome.Expired, result.Outcome);
        Assert.Empty(fixture.People());
        Assert.Single(fixture.Waiting());
    }

    [UnitFact]
    public async Task GivenNoPassword_WhenConfirming_ThenPasswordRequiredAndTheRowIsKept()
    {
        var fixture = new Fixture();
        var scope = await fixture.ScopeAsync();
        var token = await fixture.PendingAsync(scope);

        var missing = await ConfirmAsync(fixture.Confirmer(), token, null);
        var empty = await ConfirmAsync(fixture.Confirmer(), token, string.Empty);

        Assert.Equal(PendingRegistrationOutcome.PasswordRequired, missing.Outcome);
        Assert.Equal(PendingRegistrationOutcome.PasswordRequired, empty.Outcome);
        Assert.Empty(fixture.People());
        Assert.Single(fixture.Waiting());
    }

    [UnitFact]
    public async Task GivenAWrongPassword_WhenConfirming_ThenPasswordIncorrectAndTheRowIsKept()
    {
        var fixture = new Fixture();
        var scope = await fixture.ScopeAsync();
        var token = await fixture.PendingAsync(scope);

        var wrong = await ConfirmAsync(fixture.Confirmer(), token, "Wr0ng-Confirm-Pass!");

        Assert.Equal(PendingRegistrationOutcome.PasswordIncorrect, wrong.Outcome);
        Assert.Empty(fixture.People());
        Assert.Single(fixture.Waiting());

        // The refusal consumed nothing, so the registrant can still finish with the right password.
        var right = await ConfirmAsync(fixture.Confirmer(), token);

        Assert.Equal(PendingRegistrationOutcome.Confirmed, right.Outcome);
        Assert.Single(fixture.People());
        Assert.Empty(fixture.Waiting());
    }

    [UnitFact]
    public async Task GivenAnExpiredTokenAndNoPassword_WhenConfirming_ThenExpired()
    {
        var fixture = new Fixture();
        var scope = await fixture.ScopeAsync();
        var token = await fixture.PendingAsync(scope, TimeSpan.FromMinutes(-1));

        var result = await ConfirmAsync(fixture.Confirmer(), token, null);

        Assert.Equal(PendingRegistrationOutcome.Expired, result.Outcome);
    }

    [UnitFact]
    public async Task GivenTheScopeClosedSinceRegistering_WhenConfirming_ThenRefusedAndNoPerson()
    {
        var fixture = new Fixture();
        var scope = await fixture.ScopeAsync();
        var token = await fixture.PendingAsync(scope);
        scope.RegistrationMode = RegistrationModes.Closed;

        var result = await ConfirmAsync(fixture.Confirmer(), token);

        Assert.Equal(PendingRegistrationOutcome.Refused, result.Outcome);
        Assert.Empty(fixture.People());
        // The claim is not committed, so the database puts the row back (#209); the fake cannot
        // undo it, which the functional suite shows against PostgreSQL.
        Assert.Equal(0, fixture.Transactions.Committed);
    }

    [UnitFact]
    public async Task GivenTheScopeDeletedSinceRegistering_WhenConfirming_ThenRefusedAndNoPerson()
    {
        var fixture = new Fixture();
        var scope = await fixture.ScopeAsync();
        var token = await fixture.PendingAsync(scope);
        scope.IsDeleted = true;

        var result = await ConfirmAsync(fixture.Confirmer(), token);

        Assert.Equal(PendingRegistrationOutcome.Refused, result.Outcome);
        Assert.Empty(fixture.People());
        // The claim is not committed, so the database puts the row back (#209); the fake cannot
        // undo it, which the functional suite shows against PostgreSQL.
        Assert.Equal(0, fixture.Transactions.Committed);
    }

    [UnitFact]
    public async Task GivenAValidPendingToken_WhenConfirming_ThenTheScopeIsLockedBeforeTheClaim()
    {
        // Given
        var waitingAtLock = -1;
        Fixture? fixture = null;
        fixture = new Fixture
        {
            Locks = new InMemoryInvariantLocks
            {
                OnLock = () =>
                {
                    waitingAtLock = fixture!.Waiting().Count;
                    return Task.CompletedTask;
                }
            }
        };
        var scope = await fixture.ScopeAsync();
        var token = await fixture.PendingAsync(scope);

        // When
        var result = await ConfirmAsync(fixture.Confirmer(), token);

        // Then the scope's lock was taken, alone and while the row was still unclaimed (#384): the scope's lock
        // comes before any of its rows, as a hard delete of the scope takes them
        Assert.Equal(PendingRegistrationOutcome.Confirmed, result.Outcome);
        Assert.Equal([scope.Id], Assert.Single(fixture.Locks.ScopeLocks));
        Assert.Equal(0, fixture.Locks.SystemAdminLocks);
        Assert.Equal(1, waitingAtLock);
    }

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenTheScopeDeletedWhileWaitingForItsLock_WhenConfirming_ThenRefusedAndNothingIsClaimed(bool hardDeleted)
    {
        // Given a scope read live with the registration, and deleted by the request that held its lock: logically
        // (UC-04), or for good (UC-05), which takes the registration with it
        Fixture? fixture = null;
        Scope? scope = null;
        fixture = new Fixture
        {
            Locks = new InMemoryInvariantLocks
            {
                OnLock = async () =>
                {
                    if (hardDeleted)
                    {
                        await fixture!.Scopes.DeleteAsync(scope!);
                    }
                    else
                    {
                        scope!.IsDeleted = true;
                    }
                }
            }
        };
        scope = await fixture.ScopeAsync();
        var token = await fixture.PendingAsync(scope);

        // When
        var result = await ConfirmAsync(fixture.Confirmer(), token);

        // Then AF-47f, decided on the scope as it stands under the lock, before the claim: nobody is created
        // and the row is not touched
        Assert.Equal(PendingRegistrationOutcome.Refused, result.Outcome);
        Assert.Empty(fixture.People());
        Assert.Single(fixture.Waiting());
        Assert.Equal(0, fixture.Transactions.Committed);
    }

    [UnitFact]
    public async Task GivenTheAddressTakenByAPersonSinceRegistering_WhenConfirming_ThenRefusedAndNoSecondPerson()
    {
        var fixture = new Fixture();
        var scope = await fixture.ScopeAsync();
        var token = await fixture.PendingAsync(scope);
        await fixture.Persons.CreateAsync(new Person
        {
            PublicId = Guid.NewGuid(),
            Name = "Holder",
            Email = Email.ToUpperInvariant(),
            RoleId = (long)Roles.User,
            ScopeId = scope.Id,
            ScopeMembership = new ScopeUser { ScopeId = scope.Id, Scope = scope }
        });

        var result = await ConfirmAsync(fixture.Confirmer(), token);

        Assert.Equal(PendingRegistrationOutcome.Refused, result.Outcome);
        Assert.Equal("Holder", Assert.Single(fixture.People()).Name);
        // The claim is not committed, so the database puts the row back (#209); the fake cannot
        // undo it, which the functional suite shows against PostgreSQL.
        Assert.Equal(0, fixture.Transactions.Committed);
    }

    [UnitFact]
    public async Task GivenTheAddressTakenByAGoogleUserSinceRegistering_WhenConfirming_ThenRefusedAndNoPerson()
    {
        var fixture = new Fixture();
        var scope = await fixture.ScopeAsync();
        var token = await fixture.PendingAsync(scope);
        await fixture.GoogleUsers.CreateAsync(new GoogleUser
        {
            PublicId = Guid.NewGuid(),
            Name = "Google",
            Email = Email,
            GoogleId = "sub",
            ScopeId = scope.Id
        });

        var result = await ConfirmAsync(fixture.Confirmer(), token);

        Assert.Equal(PendingRegistrationOutcome.Refused, result.Outcome);
        Assert.Empty(fixture.People());
        // The claim is not committed, so the database puts the row back (#209); the fake cannot
        // undo it, which the functional suite shows against PostgreSQL.
        Assert.Equal(0, fixture.Transactions.Committed);
    }

    [UnitFact]
    public async Task GivenAUniqueViolationOnCreate_WhenConfirming_ThenRefused()
    {
        var fixture = new Fixture();
        var scope = await fixture.ScopeAsync();
        var token = await fixture.PendingAsync(scope);

        var persons = new UniqueViolationPersonRepository();

        var result = await ConfirmAsync(fixture.Confirmer(persons), token);

        // The create was attempted (the index, not an earlier check, refused it) and nothing was kept.
        Assert.Equal(PendingRegistrationOutcome.Refused, result.Outcome);
        Assert.Single(persons.Attempted);
        Assert.Empty(persons.Query().ToList());
        // The claim is not committed, so the database puts the row back (#209); the fake cannot
        // undo it, which the functional suite shows against PostgreSQL.
        Assert.Equal(0, fixture.Transactions.Committed);
    }

    [UnitFact]
    public async Task GivenARowClaimedByAConcurrentRequestAfterItWasRead_WhenConfirming_ThenAlreadyClaimed()
    {
        // A second request read the row before the first deleted it: its reader still holds a copy, the
        // table it deletes from no longer holds the row. The copy is seeded with the same id and token
        // hash as the real row, so the delete is aimed at the id the first request removed.
        var fixture = new Fixture();
        var scope = await fixture.ScopeAsync();
        var stale = new AsyncFakeRepository<PendingRegistration, long>();
        var token = await fixture.PendingAsync(scope);
        await fixture.PendingAsync(scope, into: stale, token: token);
        var original = Assert.Single(fixture.Waiting());
        var copy = Assert.Single([.. stale.Query()]);
        Assert.Equal(original.Id, copy.Id);
        Assert.Equal(original.TokenHash, copy.TokenHash);

        var first = await ConfirmAsync(fixture.Confirmer(), token);
        var second = await ConfirmAsync(fixture.Confirmer(pendingReader: stale), token);

        Assert.Equal(PendingRegistrationOutcome.Confirmed, first.Outcome);
        Assert.Equal(PendingRegistrationOutcome.AlreadyClaimed, second.Outcome);
        Assert.Single(fixture.People());
    }

    [UnitFact]
    public async Task GivenAConcurrentClaimOfTheSameToken_WhenConfirming_ThenAlreadyClaimedAndNothingLoggedAsAnError()
    {
        // Two requests read the row before either deleted it: the loser's delete reports the concurrency
        // message. That is a lost claim, not a failure, so a double submit does not see a conflict.
        var fixture = new Fixture();
        var scope = await fixture.ScopeAsync();
        var pending = new ConcurrentlyClaimedPendingRepository();
        var token = await fixture.PendingAsync(scope, into: pending);
        var logger = new RecordingLogger<PendingRegistrationConfirmer>();

        var result = await ConfirmAsync(
            fixture.Confirmer(pendingReader: pending, pendingWriter: pending, logger: logger), token);

        Assert.Equal(PendingRegistrationOutcome.AlreadyClaimed, result.Outcome);
        Assert.Empty(result.Errors);
        Assert.Empty(fixture.People());
        Assert.DoesNotContain(LogLevel.Error, logger.Entries.Select(entry => entry.Level));
    }

    [UnitFact]
    public async Task GivenWrongPasswords_WhenConfirming_ThenEachOneIsCountedAgainstTheRow()
    {
        var fixture = new Fixture();
        var scope = await fixture.ScopeAsync();
        var token = await fixture.PendingAsync(scope);

        Assert.Equal(0, Assert.Single(fixture.Waiting()).FailedAttempts);

        await ConfirmAsync(fixture.Confirmer(), token, "Wr0ng-Confirm-Pass!");
        Assert.Equal(1, Assert.Single(fixture.Waiting()).FailedAttempts);

        await ConfirmAsync(fixture.Confirmer(), token, "Wr0ng-Confirm-Pass!");
        Assert.Equal(2, Assert.Single(fixture.Waiting()).FailedAttempts);
    }

    [UnitFact]
    public async Task GivenNineWrongPasswords_WhenTheRightOneFollows_ThenTheRegistrationIsConfirmed()
    {
        var fixture = new Fixture();
        var scope = await fixture.ScopeAsync();
        var token = await fixture.PendingAsync(scope);

        for (var attempt = 0; attempt < 9; attempt++)
        {
            var wrong = await ConfirmAsync(fixture.Confirmer(), token, "Wr0ng-Confirm-Pass!");
            Assert.Equal(PendingRegistrationOutcome.PasswordIncorrect, wrong.Outcome);
        }

        Assert.Equal(9, Assert.Single(fixture.Waiting()).FailedAttempts);

        var right = await ConfirmAsync(fixture.Confirmer(), token);

        Assert.Equal(PendingRegistrationOutcome.Confirmed, right.Outcome);
        Assert.Single(fixture.People());
        Assert.Empty(fixture.Waiting());
    }

    [UnitFact]
    public async Task GivenTenWrongPasswords_WhenConfirming_ThenTheRowIsDiscardedAndTheTokenIsGone()
    {
        var fixture = new Fixture();
        var scope = await fixture.ScopeAsync();
        var token = await fixture.PendingAsync(scope);

        for (var attempt = 0; attempt < 10; attempt++)
        {
            var wrong = await ConfirmAsync(fixture.Confirmer(), token, "Wr0ng-Confirm-Pass!");

            // The tenth is still answered as a wrong password; the discard shows on the next attempt.
            Assert.Equal(PendingRegistrationOutcome.PasswordIncorrect, wrong.Outcome);
        }

        Assert.Empty(fixture.Waiting());

        var right = await ConfirmAsync(fixture.Confirmer(), token);

        Assert.Equal(PendingRegistrationOutcome.NotFound, right.Outcome);
        Assert.Empty(fixture.People());
    }

    [UnitFact]
    public async Task GivenACorrectPassword_WhenConfirming_ThenOneGuessIsChargedBeforeItIsCompared()
    {
        // The budget is spent by the same write that admits the comparison (NFR-27), so even the right
        // password costs one guess; the charge cannot wait for the outcome of the comparison.
        var fixture = new Fixture();
        var scope = await fixture.ScopeAsync();
        var token = await fixture.PendingAsync(scope);

        var result = await ConfirmAsync(fixture.Confirmer(), token);

        Assert.Equal(PendingRegistrationOutcome.Confirmed, result.Outcome);
        Assert.Equal(1, fixture.AtomicWrites.PendingGuessCharges);
    }

    [UnitFact]
    public async Task GivenNoPasswordOrAnExpiredToken_WhenConfirming_ThenNoGuessIsCharged()
    {
        var fixture = new Fixture();
        var scope = await fixture.ScopeAsync();
        var token = await fixture.PendingAsync(scope);
        var expired = await fixture.PendingAsync(scope, TimeSpan.FromMinutes(-1), email: "late@test.local");

        await ConfirmAsync(fixture.Confirmer(), token, null);
        await ConfirmAsync(fixture.Confirmer(), expired);

        Assert.Equal(0, fixture.AtomicWrites.PendingGuessCharges);
        Assert.All(fixture.Waiting(), pending => Assert.Equal(0, pending.FailedAttempts));
    }

    [UnitFact]
    public async Task GivenTheGuessBudgetIsSpent_WhenConfirming_ThenRefusedTheRowIsDeletedAndNoPasswordIsCompared()
    {
        // Ten guesses are already charged. A wrong and a right password are answered alike, and neither
        // creates a person: the comparison never ran, so the right one cannot be told from the wrong one.
        var fixture = new Fixture();
        var scope = await fixture.ScopeAsync();
        var token = await fixture.PendingAsync(scope, failedAttempts: 10);

        var wrong = await ConfirmAsync(fixture.Confirmer(), token, "Wr0ng-Confirm-Pass!");

        Assert.Equal(PendingRegistrationOutcome.Refused, wrong.Outcome);
        Assert.Empty(fixture.Waiting());

        var secondToken = await fixture.PendingAsync(scope, failedAttempts: 10);

        var right = await ConfirmAsync(fixture.Confirmer(), secondToken);

        Assert.Equal(PendingRegistrationOutcome.Refused, right.Outcome);
        Assert.Empty(fixture.Waiting());
        Assert.Empty(fixture.People());
        Assert.Equal(0, fixture.AtomicWrites.PendingGuessCharges);
    }

    [UnitFact]
    public async Task GivenTheBudgetIsSpentAndTheDeleteLosesARace_WhenConfirming_ThenRefusedAndNothingLoggedAsAnError()
    {
        var fixture = new Fixture();
        var scope = await fixture.ScopeAsync();
        var pending = new ConcurrentlyClaimedPendingRepository();
        var token = await fixture.PendingAsync(scope, into: pending, failedAttempts: 10);
        var logger = new RecordingLogger<PendingRegistrationConfirmer>();

        var result = await ConfirmAsync(
            fixture.Confirmer(pendingReader: pending, pendingWriter: pending, logger: logger), token);

        Assert.Equal(PendingRegistrationOutcome.Refused, result.Outcome);
        Assert.DoesNotContain(LogLevel.Error, logger.Entries.Select(entry => entry.Level));
        Assert.Empty(fixture.People());
    }

    [UnitFact]
    public async Task GivenTheTenthWrongPasswordAndTheDeleteLosesARace_WhenConfirming_ThenIncorrectAndNothingLoggedAsAnError()
    {
        var fixture = new Fixture();
        var scope = await fixture.ScopeAsync();
        var pending = new ConcurrentlyClaimedPendingRepository();
        var token = await fixture.PendingAsync(scope, into: pending, failedAttempts: 9);
        var logger = new RecordingLogger<PendingRegistrationConfirmer>();

        var result = await ConfirmAsync(
            fixture.Confirmer(pendingReader: pending, pendingWriter: pending, logger: logger), token,
            "Wr0ng-Confirm-Pass!");

        Assert.Equal(PendingRegistrationOutcome.PasswordIncorrect, result.Outcome);
        Assert.DoesNotContain(LogLevel.Error, logger.Entries.Select(entry => entry.Level));
    }

    [UnitFact]
    public async Task GivenTheRowCannotBeDeletedAfterTheTenthWrongPassword_WhenConfirming_ThenIncorrectAndOneErrorIsLogged()
    {
        var fixture = new Fixture();
        var scope = await fixture.ScopeAsync();
        var pending = new FailingDeletePendingRepository();
        var token = await fixture.PendingAsync(scope, into: pending, failedAttempts: 9);
        var logger = new RecordingLogger<PendingRegistrationConfirmer>();

        var result = await ConfirmAsync(
            fixture.Confirmer(pendingReader: pending, pendingWriter: pending, logger: logger), token,
            "Wr0ng-Confirm-Pass!");

        Assert.Equal(PendingRegistrationOutcome.PasswordIncorrect, result.Outcome);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.DoesNotContain(Email, entry.Text, StringComparison.OrdinalIgnoreCase);
    }

    [UnitFact]
    public async Task GivenTheClaimFailsForAnotherReason_WhenConfirming_ThenFailedWithItsErrorsAndNobodyCreated()
    {
        // Given a store refusing the claim outright, not because a concurrent request won it
        var fixture = new Fixture();
        var scope = await fixture.ScopeAsync();
        var pending = new FailingDeletePendingRepository();
        var token = await fixture.PendingAsync(scope, into: pending);
        var logger = new RecordingLogger<PendingRegistrationConfirmer>();

        // When
        var result = await ConfirmAsync(
            fixture.Confirmer(pendingReader: pending, pendingWriter: pending, logger: logger), token);

        // Then the caller is told it failed, with why, and the transaction is left to roll back
        Assert.Equal(PendingRegistrationOutcome.Failed, result.Outcome);
        Assert.Equal(["The delete was refused."], result.Errors);
        Assert.Empty(fixture.People());
        Assert.Equal(0, fixture.Transactions.Committed);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.DoesNotContain(Email, entry.Text, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenTheSupersededRowsCannotBeRemoved_WhenConfirming_ThenStillConfirmedAndOneWarningLogged(
        bool throws)
    {
        // Given two pending rows for the address, and a store that fails the clean-up after the claim: the rows
        // expire and are purged anyway, and confirming one later is refused because the address is taken
        var fixture = new Fixture();
        var scope = await fixture.ScopeAsync();
        var pending = new FailingCleanUpPendingRepository(throws);
        var token = await fixture.PendingAsync(scope, into: pending);
        await fixture.PendingAsync(scope, into: pending);
        var logger = new RecordingLogger<PendingRegistrationConfirmer>();

        // When
        var result = await ConfirmAsync(
            fixture.Confirmer(pendingReader: pending, pendingWriter: pending, logger: logger), token);

        // Then the person exists, the clean-up's own transaction is not committed, and the failure is a warning
        Assert.Equal(PendingRegistrationOutcome.Confirmed, result.Outcome);
        Assert.Single(fixture.People());
        Assert.Single(pending.Query());
        Assert.Equal(1, fixture.Transactions.Committed);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("Superseded pending registrations could not be removed", entry.Text);
        Assert.DoesNotContain(Email, entry.Text, StringComparison.OrdinalIgnoreCase);
    }
}
