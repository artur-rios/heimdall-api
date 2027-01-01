using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for CreateUserCommandHandler (UC-06 path a): main flow + AF-06b (scope missing/deleted),
// AF-06e delegation (checker allows / rejects the actor), AF-06a (duplicate email in scope,
// case-insensitive). The AF-06e ownership rule itself is covered by ScopeOwnershipCheckerTests.
public class CreateUserCommandHandlerTests
{
    private static Mock<IValidator<CreateUserCommand>> ValidValidator()
    {
        var validator = new Mock<IValidator<CreateUserCommand>>();
        validator
            .Setup(v => v.ValidateAsync(It.IsAny<CreateUserCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult());
        return validator;
    }

    private static IScopeOwnershipChecker OwnershipChecker(bool allowed = true)
    {
        var checker = new Mock<IScopeOwnershipChecker>();
        checker
            .Setup(c => c.CheckAsync(It.IsAny<int>(), It.IsAny<Guid>(), It.IsAny<long>(), ScopeIntents.Change, It.IsAny<CancellationToken>()))
            .ReturnsAsync(allowed ? ScopeAccess.Allowed : ScopeAccess.Denied);
        return checker.Object;
    }

    private static async Task<(AsyncFakeRepository<Scope, long> scopes, Scope scope)> ScopeStoreAsync()
    {
        var scopes = new AsyncFakeRepository<Scope, long>();
        var scope = new Scope { PublicId = Guid.NewGuid(), Name = "Acme", IsDeleted = false };
        await scopes.CreateAsync(scope);
        return (scopes, scope);
    }

    private static CreateUserCommand Command(Guid scopeId, int actingRole, Guid actingPersonId) => new()
    {
        ScopeId = scopeId,
        Name = "User",
        Email = $"user-{Guid.NewGuid():N}@test.local",
        Password = "Str0ngPass!",
        ActingRole = actingRole,
        ActingPersonId = actingPersonId
    };

    [UnitFact]
    public async Task GivenEmailHeldByAGoogleUserOfTheScope_WhenHandlingCreateUser_ThenReturnsEmailAlreadyExists()
    {
        // Given a scope where the address is already a Google User's (FR-GO-07). The rule used to
        // hold in one direction only: GoogleSignInCommandHandler refused an address a User held,
        // while this handler ignored the GOOGLE_USER table entirely — so the scope ended up with two
        // identities for one address, each with its own PublicId and its own way in.
        var (scopes, scope) = await ScopeStoreAsync();
        var persons = new AsyncFakeRepository<Person, long>();
        var email = SentLinks.Verification();
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var command = Command(scope.PublicId, (int)Roles.SystemAdmin, actingPersonId: Guid.NewGuid());

        await googleUsers.CreateAsync(new GoogleUser
        {
            PublicId = Guid.NewGuid(),
            GoogleId = "google-sub",
            // Cased differently on purpose: addresses are compared case-insensitively everywhere.
            Email = command.Email.ToUpperInvariant(),
            ScopeId = scope.Id
        });

        var handler = new CreateUserCommandHandler(
            ValidValidator().Object, scopes, persons, googleUsers, persons, OwnershipChecker(),
            email.Object, NoCustomerLimits.Instance, InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance,
            NullLogger<CreateUserCommandHandler>.Instance);

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(PersonMessages.EmailAlreadyExists, output.Errors);
        Assert.Empty(persons.Query().ToList());
        email.Verify(service => service.IssueAndSendAsync(It.IsAny<Person>()), Times.Never);
    }

    [UnitFact]
    public async Task GivenEmailHeldByAGoogleUserOfAnotherScope_WhenHandlingCreateUser_ThenUserIsCreated()
    {
        // Given the same address in a different scope. Scopes are the tenancy boundary, so this is
        // not a conflict — the check has to be per scope, not global.
        var (scopes, scope) = await ScopeStoreAsync();
        var otherScope = new Scope { PublicId = Guid.NewGuid(), Name = "Other" };
        await scopes.CreateAsync(otherScope);

        var persons = new AsyncFakeRepository<Person, long>();
        var email = SentLinks.Verification();
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var command = Command(scope.PublicId, (int)Roles.SystemAdmin, actingPersonId: Guid.NewGuid());

        await googleUsers.CreateAsync(new GoogleUser
        {
            PublicId = Guid.NewGuid(),
            GoogleId = "google-sub",
            Email = command.Email,
            ScopeId = otherScope.Id
        });

        var handler = new CreateUserCommandHandler(
            ValidValidator().Object, scopes, persons, googleUsers, persons, OwnershipChecker(),
            email.Object, NoCustomerLimits.Instance, InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance,
            NullLogger<CreateUserCommandHandler>.Instance);

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Single([.. persons.Query()]);
    }

    [UnitFact]
    public async Task GivenSystemAdminAndUniqueEmail_WhenHandlingCreateUser_ThenUserWithMembershipIsCreated()
    {
        // Given a SystemAdmin actor (ownership allowed) and an empty scope
        var (scopes, scope) = await ScopeStoreAsync();
        var persons = new AsyncFakeRepository<Person, long>();
        var email = SentLinks.Verification();
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var handler = new CreateUserCommandHandler(
            ValidValidator().Object, scopes, persons, googleUsers, persons, OwnershipChecker(),
            email.Object, NoCustomerLimits.Instance, InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance,
            NullLogger<CreateUserCommandHandler>.Instance);
        var command = Command(scope.PublicId, (int)Roles.SystemAdmin, actingPersonId: Guid.NewGuid());

        // When
        var output = await handler.HandleAsync(command);

        // Then — output
        Assert.True(output.Success);
        Assert.Equal(scope.PublicId, output.Data!.ScopeId);
        Assert.Equal((int)Roles.User, output.Data.Role);
        Assert.Contains(PersonMessages.PersonCreatedSuccessfully, output.Messages);

        // Then — a User with a SCOPE_USER row pointing at the scope's internal Id
        var stored = (await persons.GetAllAsync()).Data!.Single();
        Assert.Equal((long)Roles.User, stored.RoleId);
        Assert.NotNull(stored.ScopeMembership);
        Assert.Equal(scope.Id, stored.ScopeMembership!.ScopeId);
        email.Verify(e => e.IssueAndSendAsync(It.IsAny<Person>()), Times.Once);
    }

    [UnitFact]
    public async Task GivenAValidRequest_WhenHandlingCreateUser_ThenTheScopeIsLockedAndTheCreationCommitted()
    {
        // Given
        var (scopes, scope) = await ScopeStoreAsync();
        var persons = new AsyncFakeRepository<Person, long>();
        var transactions = new InMemoryWriteTransactions();
        var storedAtLock = -1;
        var locks = new InMemoryInvariantLocks
        {
            OnLock = () =>
            {
                storedAtLock = persons.Query().Count();
                return Task.CompletedTask;
            }
        };
        var handler = new CreateUserCommandHandler(
            ValidValidator().Object, scopes, persons, new AsyncFakeRepository<GoogleUser, long>(), persons,
            OwnershipChecker(), SentLinks.Verification().Object, NoCustomerLimits.Instance, transactions, locks,
            NullLogger<CreateUserCommandHandler>.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId, (int)Roles.SystemAdmin, Guid.NewGuid()));

        // Then the scope's lock was taken, alone and before the person was written, in one committed transaction
        // (#384): a deletion of the scope runs wholly before the creation or wholly after it
        Assert.True(output.Success);
        Assert.Equal([scope.Id], Assert.Single(locks.ScopeLocks));
        Assert.Equal(0, locks.SystemAdminLocks);
        Assert.Equal(0, storedAtLock);
        Assert.Equal(1, transactions.Begun);
        Assert.Equal(1, transactions.Committed);
    }

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenTheScopeDeletedWhileWaitingForItsLock_WhenHandlingCreateUser_ThenScopeNotFoundAndNobodyIsCreated(
        bool hardDeleted)
    {
        // Given a scope found live, and deleted by the request that held its lock: logically (UC-04) or for good (UC-05)
        var (scopes, scope) = await ScopeStoreAsync();
        var persons = new AsyncFakeRepository<Person, long>();
        var email = SentLinks.Verification();
        var transactions = new InMemoryWriteTransactions();
        var locks = new InMemoryInvariantLocks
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
        var handler = new CreateUserCommandHandler(
            ValidValidator().Object, scopes, persons, new AsyncFakeRepository<GoogleUser, long>(), persons,
            OwnershipChecker(), email.Object, NoCustomerLimits.Instance, transactions, locks,
            NullLogger<CreateUserCommandHandler>.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId, (int)Roles.SystemAdmin, Guid.NewGuid()));

        // Then AF-06b, decided on the scope as it stands under the lock: no person, no email, nothing committed
        Assert.False(output.Success);
        Assert.Equal([PersonMessages.ScopeNotFound], output.Errors);
        Assert.Empty(persons.Query().ToList());
        Assert.Equal(0, transactions.Committed);
        Assert.Equal(1, transactions.RolledBack);
        email.Verify(service => service.IssueAndSendAsync(It.IsAny<Person>()), Times.Never);
    }

    [UnitFact]
    public async Task GivenActorAllowedForScope_WhenHandlingCreateUser_ThenUserIsCreated()
    {
        // Given the ownership checker allows the actor (e.g. a ScopeAdmin who owns the scope)
        var (scopes, scope) = await ScopeStoreAsync();
        var persons = new AsyncFakeRepository<Person, long>();
        var email = SentLinks.Verification();
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var handler = new CreateUserCommandHandler(
            ValidValidator().Object, scopes, persons, googleUsers, persons, OwnershipChecker(allowed: true),
            email.Object, NoCustomerLimits.Instance, InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance,
            NullLogger<CreateUserCommandHandler>.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId, (int)Roles.ScopeAdmin, actingPersonId: Guid.NewGuid()));

        // Then
        Assert.True(output.Success);
        Assert.Equal((int)Roles.User, output.Data!.Role);
    }

    [UnitFact]
    public async Task GivenActorNotAllowedForScope_WhenHandlingCreateUser_ThenReturnsNotScopeOwner()
    {
        // Given the ownership checker rejects the actor (AF-06e)
        var (scopes, scope) = await ScopeStoreAsync();
        var persons = new AsyncFakeRepository<Person, long>();
        var email = SentLinks.Verification();
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var handler = new CreateUserCommandHandler(
            ValidValidator().Object, scopes, persons, googleUsers, persons, OwnershipChecker(allowed: false),
            email.Object, NoCustomerLimits.Instance, InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance,
            NullLogger<CreateUserCommandHandler>.Instance);

        // When
        var output = await handler.HandleAsync(Command(scope.PublicId, (int)Roles.ScopeAdmin, actingPersonId: Guid.NewGuid()));

        // Then
        Assert.False(output.Success);
        Assert.Contains(PersonMessages.NotScopeOwner, output.Errors);
        email.Verify(e => e.IssueAndSendAsync(It.IsAny<Person>()), Times.Never);
    }

    [UnitFact]
    public async Task GivenMissingScope_WhenHandlingCreateUser_ThenReturnsScopeNotFound()
    {
        // Given an empty scope store (AF-06b)
        var scopes = new AsyncFakeRepository<Scope, long>();
        var persons = new AsyncFakeRepository<Person, long>();
        var email = SentLinks.Verification();
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var handler = new CreateUserCommandHandler(
            ValidValidator().Object, scopes, persons, googleUsers, persons, OwnershipChecker(),
            email.Object, NoCustomerLimits.Instance, InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance,
            NullLogger<CreateUserCommandHandler>.Instance);

        // When
        var output = await handler.HandleAsync(Command(Guid.NewGuid(), (int)Roles.SystemAdmin, Guid.NewGuid()));

        // Then
        Assert.False(output.Success);
        Assert.Contains(PersonMessages.ScopeNotFound, output.Errors);
    }

    [UnitFact]
    public async Task GivenDuplicateEmailInScope_WhenHandlingCreateUser_ThenReturnsEmailAlreadyExists()
    {
        // Given a scope that already has a User with the target email (AF-06a)
        var (scopes, scope) = await ScopeStoreAsync();
        var persons = new AsyncFakeRepository<Person, long>();
        var command = Command(scope.PublicId, (int)Roles.SystemAdmin, Guid.NewGuid());
        await persons.CreateAsync(new Person
        {
            Email = command.Email,
            RoleId = (long)Roles.User,
            IsDeleted = false,
            ScopeId = scope.Id,
            ScopeMembership = new ScopeUser { ScopeId = scope.Id }
        });
        var email = SentLinks.Verification();
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var handler = new CreateUserCommandHandler(
            ValidValidator().Object, scopes, persons, googleUsers, persons, OwnershipChecker(),
            email.Object, NoCustomerLimits.Instance, InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance,
            NullLogger<CreateUserCommandHandler>.Instance);

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(PersonMessages.EmailAlreadyExists, output.Errors);
    }

    [UnitFact]
    public async Task GivenDuplicateEmailInScopeDifferentCase_WhenHandlingCreateUser_ThenReturnsEmailAlreadyExists()
    {
        // Given a scope User whose email differs from the request only by case (AF-06a is
        // case-insensitive)
        var (scopes, scope) = await ScopeStoreAsync();
        var persons = new AsyncFakeRepository<Person, long>();
        var command = Command(scope.PublicId, (int)Roles.SystemAdmin, Guid.NewGuid());
        await persons.CreateAsync(new Person
        {
            Email = command.Email.ToUpperInvariant(),
            RoleId = (long)Roles.User,
            IsDeleted = false,
            ScopeId = scope.Id,
            ScopeMembership = new ScopeUser { ScopeId = scope.Id }
        });
        var email = SentLinks.Verification();
        var googleUsers = new AsyncFakeRepository<GoogleUser, long>();
        var handler = new CreateUserCommandHandler(
            ValidValidator().Object, scopes, persons, googleUsers, persons, OwnershipChecker(),
            email.Object, NoCustomerLimits.Instance, InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance,
            NullLogger<CreateUserCommandHandler>.Instance);

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(PersonMessages.EmailAlreadyExists, output.Errors);
    }

    [UnitFact]
    public async Task GivenAPaddedEmail_WhenHandlingCreateUser_ThenTheTrimmedAddressIsStored()
    {
        // Given — sign-in and recovery match the stored address exactly (case aside)
        var (scopes, scope) = await ScopeStoreAsync();
        var persons = new AsyncFakeRepository<Person, long>();
        var email = SentLinks.Verification();
        var handler = new CreateUserCommandHandler(
            ValidValidator().Object, scopes, persons, new AsyncFakeRepository<GoogleUser, long>(), persons,
            OwnershipChecker(), email.Object, NoCustomerLimits.Instance, InMemoryWriteTransactions.Instance, InMemoryInvariantLocks.Instance,
            NullLogger<CreateUserCommandHandler>.Instance);
        var command = Command(scope.PublicId, (int)Roles.SystemAdmin, actingPersonId: Guid.NewGuid());
        var address = command.Email;
        command.Email = $"  {address} ";

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Equal(address, (await persons.GetAllAsync()).Data!.Single().Email);
    }
}
