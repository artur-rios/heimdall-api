using System.Text;
using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Input.Validation;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Output;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using Moq;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for RegisterCommandHandler. Without a code (UC-47 request path), like UC-12's handler, nothing may
// depend on whether the address is taken: it checks the scope (which says nothing about any address), hashes,
// queues and answers; the address-dependent work is RegistrationProcessor's. With a code (UC-68, FR-RI-20,
// FR-RI-21) the request is decided before it is answered: the scope's mode, the code, then the verified User and
// the spent code in one transaction.
public class RegisterCommandHandlerTests
{
    private const string Password = "a-long-enough-secret";
    private const string InvitedEmail = "invited@test.local";

    private readonly AsyncFakeRepository<Person, long> _persons = new();
    private readonly AsyncFakeRepository<GoogleUser, long> _googleUsers = new();
    private readonly AsyncFakeRepository<RegistrationInvitation, long> _invitations = new();
    private readonly InMemoryWriteTransactions _transactions = new();
    private InMemoryInvariantLocks _locks = new();

    private sealed class RecordingQueue(bool accepts = true) : IRegistrationQueue
    {
        public List<RegistrationRequest> Queued { get; } = [];

        public bool TryEnqueue(RegistrationRequest request)
        {
            if (accepts)
            {
                Queued.Add(request);
            }

            return accepts;
        }
    }

    private static async Task<(AsyncFakeRepository<Scope, long> scopes, Scope scope)> ScopeStoreAsync(
        bool open = true, bool isDeleted = false, RegistrationModes? mode = null)
    {
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = new Scope
        {
            PublicId = Guid.NewGuid(),
            Name = "Acme",
            RegistrationMode = mode ?? (open ? RegistrationModes.OpenWithoutInvites : RegistrationModes.Closed),
            IsDeleted = isDeleted,
            DefaultLegalBasis = (int)LegalBases.LegitimateInterests
        };
        await scopes.CreateAsync(scope);
        return (scopes, scope);
    }

    private static RegisterCommand Command(Guid? scopeId, string email = "new@test.local", string? code = null) => new()
    {
        Name = "New Person",
        Email = email,
        Password = Password,
        ScopeId = scopeId,
        InvitationCode = code
    };

    // A person store whose create fails as the database reports it; reading is the fake's.
    private sealed class FailingCreatePersonRepository(string error)
        : AsyncFakeRepository<Person, long>, IAsyncRepository<Person, long>
    {
        Task<DataOutput<long>> IAsyncRepository<Person, long>.CreateAsync(Person entity, CancellationToken cancellationToken) =>
            Task.FromResult(DataOutput<long>.New.WithError(error));
    }

    private RegisterCommandHandler Handler(
        AsyncFakeRepository<Scope, long> scopes, IRegistrationQueue queue, IAsyncRepository<Person, long>? writer = null) =>
        new(new RegisterCommandValidator(), scopes, queue, _persons, _googleUsers, writer ?? _persons,
            new InvitationRedemption(new InMemoryRegistrationInvitations(_invitations), _transactions, _locks),
            NoCustomerLimits.Instance);

    private async Task<(RegistrationInvitation Invitation, string Code)> InvitationAsync(
        Scope scope, string email = InvitedEmail)
    {
        var code = InvitationCode.New();
        var invitation = new RegistrationInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scope.Id,
            Kind = RegistrationInvitationKinds.ScopeUser,
            Email = email,
            CodeHash = code.Hash,
            CreatedAt = DateTime.UtcNow.AddDays(-1),
            ExpiresAt = DateTime.UtcNow.AddDays(1)
        };
        await _invitations.CreateAsync(invitation);
        return (invitation, code.Display);
    }

    private static void AssertNothingSpentOrCharged(RegistrationInvitation invitation)
    {
        Assert.Null(invitation.UsedAt);
        Assert.Null(invitation.RegisteredPersonPublicId);
        Assert.Equal(0, invitation.FailedAttempts);
    }

    private static void AssertGenericAcceptance(DataOutput<RegisterCommandOutput?> output)
    {
        Assert.True(output.Success);
        Assert.Empty(output.Errors);
        Assert.Contains(AuthMessages.RegistrationRequested, output.Messages);
    }

    [UnitFact]
    public async Task GivenAnOpenScope_WhenRegistering_ThenOneRequestIsQueuedAndAnsweredGenerically()
    {
        var (scopes, scope) = await ScopeStoreAsync();
        var queue = new RecordingQueue();

        var output = await Handler(scopes, queue).HandleAsync(Command(scope.PublicId));

        AssertGenericAcceptance(output);
        var queued = Assert.Single(queue.Queued);
        Assert.Equal(scope.PublicId, queued.ScopeId);
        Assert.Equal("New Person", queued.Name);
        Assert.Equal("new@test.local", queued.Email);
        Assert.NotEmpty(queued.PasswordHash);
        Assert.NotEmpty(queued.Salt);
    }

    [UnitFact]
    public async Task GivenAnOpenScope_WhenRegistering_ThenOnlyAHashThatVerifiesAgainstThePasswordIsQueued()
    {
        var (scopes, scope) = await ScopeStoreAsync();
        var queue = new RecordingQueue();

        await Handler(scopes, queue).HandleAsync(Command(scope.PublicId));

        var queued = Assert.Single(queue.Queued);
        Assert.NotEqual(Encoding.UTF8.GetBytes(Password), queued.PasswordHash);
        Assert.True(await PasswordHashGate.Shared.TextMatchesAsync(Password, queued.PasswordHash, queued.Salt));
    }

    [UnitFact]
    public async Task GivenAnEmailWithSurroundingSpaces_WhenRegistering_ThenItIsQueuedTrimmed()
    {
        var (scopes, scope) = await ScopeStoreAsync();
        var queue = new RecordingQueue();

        await Handler(scopes, queue).HandleAsync(Command(scope.PublicId, email: "  new@test.local "));

        Assert.Equal("new@test.local", Assert.Single(queue.Queued).Email);
    }

    [UnitFact]
    public async Task GivenAFullQueue_WhenRegistering_ThenTheAnswerIsUnchanged()
    {
        var (scopes, scope) = await ScopeStoreAsync();

        var output = await Handler(scopes, new RecordingQueue(accepts: false)).HandleAsync(Command(scope.PublicId));

        AssertGenericAcceptance(output);
    }

    [UnitFact]
    public async Task GivenAClosedScope_WhenRegistering_ThenRegistrationUnavailableAndNothingQueued()
    {
        var (scopes, scope) = await ScopeStoreAsync(open: false);
        var queue = new RecordingQueue();

        var output = await Handler(scopes, queue).HandleAsync(Command(scope.PublicId));

        Assert.Contains(AuthMessages.RegistrationUnavailable, output.Errors);
        Assert.Empty(queue.Queued);
    }

    [UnitFact]
    public async Task GivenADeletedScope_WhenRegistering_ThenRegistrationUnavailableAndNothingQueued()
    {
        var (scopes, scope) = await ScopeStoreAsync(isDeleted: true);
        var queue = new RecordingQueue();

        var output = await Handler(scopes, queue).HandleAsync(Command(scope.PublicId));

        Assert.Contains(AuthMessages.RegistrationUnavailable, output.Errors);
        Assert.Empty(queue.Queued);
    }

    [UnitFact]
    public async Task GivenAnUnknownScope_WhenRegistering_ThenRegistrationUnavailableAndNothingQueued()
    {
        var (scopes, _) = await ScopeStoreAsync();
        var queue = new RecordingQueue();

        var output = await Handler(scopes, queue).HandleAsync(Command(Guid.NewGuid()));

        Assert.Contains(AuthMessages.RegistrationUnavailable, output.Errors);
        Assert.Empty(queue.Queued);
    }

    [UnitFact]
    public async Task GivenInvalidInput_WhenRegistering_ThenValidationErrorAndNothingQueued()
    {
        var (scopes, scope) = await ScopeStoreAsync();
        var queue = new RecordingQueue();

        var output = await Handler(scopes, queue).HandleAsync(Command(scope.PublicId, email: "nope"));

        Assert.Contains(PersonMessages.EmailInvalid, output.Errors);
        Assert.Empty(queue.Queued);
    }

    [UnitTheory]
    [InlineData(RegistrationModes.OpenWithoutInvites)]
    [InlineData(RegistrationModes.OpenWithInvites)]
    public async Task GivenNoCode_WhenRegistering_ThenNoPersonOrGoogleUserIsReadOrWritten(RegistrationModes mode)
    {
        // Given — AF-47b's timing half: stores that fail the test if the codeless path touches them at all
        var (scopes, scope) = await ScopeStoreAsync(mode: mode);
        var queue = new RecordingQueue();
        var persons = new Mock<IAsyncRepository<Person, long>>(MockBehavior.Strict);
        var googleUsers = new Mock<IAsyncReadOnlyRepository<GoogleUser, long>>(MockBehavior.Strict);
        var handler = new RegisterCommandHandler(
            new RegisterCommandValidator(), scopes, queue, persons.Object, googleUsers.Object, persons.Object,
            new InvitationRedemption(new InMemoryRegistrationInvitations(_invitations), _transactions, _locks),
            NoCustomerLimits.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId));

        // Then
        AssertGenericAcceptance(output);
        Assert.Single(queue.Queued);
        persons.VerifyNoOtherCalls();
        googleUsers.VerifyNoOtherCalls();
        Assert.Equal(0, _transactions.Begun);
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task GivenInviteOnlyWithoutCode_WhenRegistering_ThenForbiddenByInvitationOnly(string? code)
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync(mode: RegistrationModes.InviteOnly);
        var queue = new RecordingQueue();

        // When
        var output = await Handler(scopes, queue).HandleAsync(Command(scope.PublicId, code: code));

        // Then
        Assert.False(output.Success);
        Assert.Equal([AuthMessages.RegistrationByInvitationOnly], output.Errors);
        Assert.Empty(queue.Queued);
        Assert.Empty(_persons.Query());
    }

    [UnitFact]
    public async Task GivenOpenWithoutInvitesAndACode_WhenRegistering_ThenInvalidCode()
    {
        // Given — even a code that would be valid in an accepting mode
        var (scopes, scope) = await ScopeStoreAsync(mode: RegistrationModes.OpenWithoutInvites);
        var (invitation, code) = await InvitationAsync(scope);
        var queue = new RecordingQueue();

        // When
        var output = await Handler(scopes, queue).HandleAsync(Command(scope.PublicId, InvitedEmail, code));

        // Then
        Assert.Equal([AuthMessages.InvitationCodeInvalid], output.Errors);
        Assert.Empty(queue.Queued);
        Assert.Empty(_persons.Query());
        AssertNothingSpentOrCharged(invitation);
    }

    [UnitFact]
    public async Task GivenOpenWithInvitesWithoutCode_WhenRegistering_ThenQueuedAsUC47()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync(mode: RegistrationModes.OpenWithInvites);
        var queue = new RecordingQueue();

        // When
        var output = await Handler(scopes, queue).HandleAsync(Command(scope.PublicId));

        // Then
        AssertGenericAcceptance(output);
        Assert.Null(output.Data!.PersonId);
        Assert.Equal(scope.PublicId, Assert.Single(queue.Queued).ScopeId);
        Assert.Empty(_persons.Query());
    }

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenAClosedScopeAndACode_WhenRegistering_ThenRegistrationUnavailable(bool deleted)
    {
        // Given — a closed scope, or a deleted one whose mode still accepts invitations; the address is another's,
        // so a look at the code would charge it
        var (scopes, scope) = deleted
            ? await ScopeStoreAsync(isDeleted: true, mode: RegistrationModes.InviteOnly)
            : await ScopeStoreAsync(mode: RegistrationModes.Closed);
        var (invitation, code) = await InvitationAsync(scope);
        var queue = new RecordingQueue();

        // When
        var output = await Handler(scopes, queue).HandleAsync(Command(scope.PublicId, "stranger@test.local", code));

        // Then — AF-68a: the code is not looked at
        Assert.Equal([AuthMessages.RegistrationUnavailable], output.Errors);
        Assert.Empty(queue.Queued);
        Assert.Empty(_persons.Query());
        AssertNothingSpentOrCharged(invitation);
    }

    [UnitFact]
    public async Task GivenAnUnknownScopeAndACode_WhenRegistering_ThenRegistrationUnavailable()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync(mode: RegistrationModes.InviteOnly);
        var (_, code) = await InvitationAsync(scope);

        // When
        var output = await Handler(scopes, new RecordingQueue()).HandleAsync(Command(Guid.NewGuid(), InvitedEmail, code));

        // Then
        Assert.Equal([AuthMessages.RegistrationUnavailable], output.Errors);
    }

    [UnitTheory]
    [InlineData(RegistrationModes.InviteOnly)]
    [InlineData(RegistrationModes.OpenWithInvites)]
    public async Task GivenAValidCode_WhenRegistering_ThenVerifiedUserCreatedAndCodeSpent(RegistrationModes mode)
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync(mode: mode);
        var (invitation, code) = await InvitationAsync(scope);
        var queue = new RecordingQueue();

        // When
        var output = await Handler(scopes, queue).HandleAsync(Command(scope.PublicId, $" {InvitedEmail} ", code));

        // Then — the answer
        Assert.True(output.Success);
        Assert.Equal([AuthMessages.AccountCreated], output.Messages);
        Assert.Empty(output.Errors);

        // And the User, verified, in the scope, with its legal basis (NFR-23)
        var person = Assert.Single(_persons.Query());
        Assert.Equal(person.PublicId, output.Data!.PersonId);
        Assert.Equal("New Person", person.Name);
        Assert.Equal(InvitedEmail, person.Email);
        Assert.Equal((long)Roles.User, person.RoleId);
        Assert.True(person.EmailVerified);
        Assert.Equal(scope.Id, person.ScopeId);
        Assert.Equal(scope.Id, person.ScopeMembership!.ScopeId);
        Assert.Equal((int)LegalBases.LegitimateInterests, person.LegalBasis);
        Assert.Equal(LegalBasisRecorder.CurrentPrivacyNoticeVersion, person.PrivacyNoticeVersion);
        Assert.NotNull(person.BasisRecordedAt);
        Assert.True(await PasswordHashGate.Shared.TextMatchesAsync(Password, person.PasswordHash, person.Salt));

        // And the code spent for it, in one committed transaction, without the queue
        Assert.NotNull(invitation.UsedAt);
        Assert.Equal(person.PublicId, invitation.RegisteredPersonPublicId);
        Assert.Equal(0, invitation.FailedAttempts);
        Assert.Equal(1, _transactions.Committed);
        Assert.Empty(queue.Queued);
    }

    [UnitFact]
    public async Task GivenTheWrongAddress_WhenRegistering_ThenInvalidCodeAndOneAttemptCharged()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync(mode: RegistrationModes.InviteOnly);
        var (invitation, code) = await InvitationAsync(scope);

        // When
        var output = await Handler(scopes, new RecordingQueue())
            .HandleAsync(Command(scope.PublicId, "guess@test.local", code));

        // Then
        Assert.Equal([AuthMessages.InvitationCodeInvalid], output.Errors);
        Assert.Equal(1, invitation.FailedAttempts);
        Assert.Null(invitation.UsedAt);
        Assert.Empty(_persons.Query());
        Assert.Equal(0, _transactions.Begun);
    }

    [UnitFact]
    public async Task GivenTheInvitedAddressInOtherCase_WhenRegistering_ThenCreatedAndNoAttemptCharged()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync(mode: RegistrationModes.InviteOnly);
        var (invitation, code) = await InvitationAsync(scope, "Invited.Person@Test.Local");

        // When
        var output = await Handler(scopes, new RecordingQueue())
            .HandleAsync(Command(scope.PublicId, "invited.person@test.local", code.ToLowerInvariant()));

        // Then
        Assert.Equal([AuthMessages.AccountCreated], output.Messages);
        Assert.Single(_persons.Query());
        Assert.Equal(0, invitation.FailedAttempts);
        Assert.NotNull(invitation.UsedAt);
    }

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenTheScopeDeletedWhileWaitingForItsLock_WhenRegisteringWithACode_ThenRegistrationUnavailableAndCodeNotSpent(
        bool hardDeleted)
    {
        // Given a scope found live and its code claimed, and the scope deleted by the request that held its lock:
        // logically (UC-04) or for good (UC-05)
        var (scopes, scope) = await ScopeStoreAsync(mode: RegistrationModes.InviteOnly);
        var (invitation, code) = await InvitationAsync(scope);
        _locks = new InMemoryInvariantLocks
        {
            OnLock = async () =>
            {
                if (hardDeleted)
                {
                    await scopes.DeleteAsync(scope);
                }
                else
                {
                    scope.IsDeleted = true;
                }
            }
        };

        // When
        var output = await Handler(scopes, new RecordingQueue()).HandleAsync(Command(scope.PublicId, InvitedEmail, code));

        // Then AF-68a, decided on the scope as it stands under the lock (#384): nobody is created, nothing is spent
        Assert.Equal([AuthMessages.RegistrationUnavailable], output.Errors);
        Assert.Equal([scope.Id], Assert.Single(_locks.ScopeLocks));
        Assert.Empty(_persons.Query());
        AssertNothingSpentOrCharged(invitation);
        Assert.Equal(0, _transactions.Committed);
    }

    [UnitFact]
    public async Task GivenTheAddressTakenSinceInvitation_WhenRegistering_ThenConflictAndCodeNotSpent()
    {
        // Given — a live User of the scope holds the address, in another case
        var (scopes, scope) = await ScopeStoreAsync(mode: RegistrationModes.InviteOnly);
        var (invitation, code) = await InvitationAsync(scope);
        await _persons.CreateAsync(new Person
        {
            Name = "Holder",
            Email = InvitedEmail.ToUpperInvariant(),
            RoleId = (long)Roles.User,
            ScopeId = scope.Id,
            ScopeMembership = new ScopeUser { ScopeId = scope.Id }
        });

        // When
        var output = await Handler(scopes, new RecordingQueue()).HandleAsync(Command(scope.PublicId, InvitedEmail, code));

        // Then
        Assert.Equal([AuthMessages.AddressAlreadyRegistered], output.Errors);
        Assert.Single(_persons.Query());
        AssertNothingSpentOrCharged(invitation);
        Assert.Equal(0, _transactions.Committed);
    }

    [UnitFact]
    public async Task GivenAGoogleUserOfTheScopeHoldsTheAddress_WhenRegistering_ThenConflictAndCodeNotSpent()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync(mode: RegistrationModes.InviteOnly);
        var (invitation, code) = await InvitationAsync(scope);
        await _googleUsers.CreateAsync(new GoogleUser
        {
            GoogleId = "google-sub",
            Name = "Holder",
            Email = InvitedEmail,
            ScopeId = scope.Id
        });

        // When
        var output = await Handler(scopes, new RecordingQueue()).HandleAsync(Command(scope.PublicId, InvitedEmail, code));

        // Then
        Assert.Equal([AuthMessages.AddressAlreadyRegistered], output.Errors);
        Assert.Empty(_persons.Query());
        AssertNothingSpentOrCharged(invitation);
    }

    [UnitFact]
    public async Task GivenTheAddressHeldInAnotherScopeOrByADeletedUser_WhenRegistering_ThenCreated()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync(mode: RegistrationModes.InviteOnly);
        var (_, code) = await InvitationAsync(scope);
        await _persons.CreateAsync(new Person
        {
            Name = "Elsewhere",
            Email = InvitedEmail,
            RoleId = (long)Roles.User,
            ScopeId = scope.Id + 1,
            ScopeMembership = new ScopeUser { ScopeId = scope.Id + 1 }
        });
        await _persons.CreateAsync(new Person
        {
            Name = "Gone",
            Email = InvitedEmail,
            RoleId = (long)Roles.User,
            ScopeId = scope.Id,
            IsDeleted = true,
            ScopeMembership = new ScopeUser { ScopeId = scope.Id }
        });

        // When
        var output = await Handler(scopes, new RecordingQueue()).HandleAsync(Command(scope.PublicId, InvitedEmail, code));

        // Then
        Assert.Equal([AuthMessages.AccountCreated], output.Messages);
    }

    [UnitFact]
    public async Task GivenMalformedInputAndACode_WhenRegistering_ThenValidationErrorAndTheCodeIsNotLookedAt()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync(mode: RegistrationModes.InviteOnly);
        var (invitation, code) = await InvitationAsync(scope);

        // When — a short password, from an address the code was not sent to
        var command = Command(scope.PublicId, "guess@test.local", code);
        command.Password = "short";
        var output = await Handler(scopes, new RecordingQueue()).HandleAsync(command);

        // Then
        Assert.Contains(PersonMessages.PasswordTooShort, output.Errors);
        AssertNothingSpentOrCharged(invitation);
    }

    [UnitFact]
    public async Task GivenTheUniqueIndexRefusesTheUser_WhenRegistering_ThenConflictAndCodeNotSpent()
    {
        // Given — a concurrent registration of the address, without this code, committed first
        var (scopes, scope) = await ScopeStoreAsync(mode: RegistrationModes.InviteOnly);
        var (invitation, code) = await InvitationAsync(scope);
        var writer = new FailingCreatePersonRepository(RelationalErrors.UniqueViolationMessage);

        // When
        var output = await Handler(scopes, new RecordingQueue(), writer)
            .HandleAsync(Command(scope.PublicId, InvitedEmail, code));

        // Then
        Assert.Equal([AuthMessages.AddressAlreadyRegistered], output.Errors);
        AssertNothingSpentOrCharged(invitation);
        Assert.Equal(0, _transactions.Committed);
    }

    [UnitFact]
    public async Task GivenTheStoreFailsCreatingTheUser_WhenRegistering_ThenItsErrorAndCodeNotSpent()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync(mode: RegistrationModes.InviteOnly);
        var (invitation, code) = await InvitationAsync(scope);
        var writer = new FailingCreatePersonRepository(RelationalErrors.TransientMessage);

        // When
        var output = await Handler(scopes, new RecordingQueue(), writer)
            .HandleAsync(Command(scope.PublicId, InvitedEmail, code));

        // Then — answered as the repository reports it (503), and nothing kept
        Assert.Equal([RelationalErrors.TransientMessage], output.Errors);
        AssertNothingSpentOrCharged(invitation);
        Assert.Equal(0, _transactions.Committed);
        Assert.Equal(1, _transactions.RolledBack);
    }
}
