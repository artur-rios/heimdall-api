using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using FluentValidation;
using FluentValidation.Results;
using Moq;

namespace ArturRios.Heimdall.Command.Tests;

public class UpdateScopeCommandHandlerTests
{
    private static Mock<IValidator<UpdateScopeCommand>> ValidValidator()
    {
        var validator = new Mock<IValidator<UpdateScopeCommand>>();
        validator
            .Setup(v => v.ValidateAsync(It.IsAny<UpdateScopeCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult());
        return validator;
    }

    private static IScopeOwnershipChecker Ownership(ScopeAccess access = ScopeAccess.Allowed)
    {
        var checker = new Mock<IScopeOwnershipChecker>();
        checker
            .Setup(x => x.CheckAsync(It.IsAny<int>(), It.IsAny<Guid>(), It.IsAny<long>(), ScopeIntents.Change, It.IsAny<CancellationToken>()))
            .ReturnsAsync(access);
        // Any other intent is answered Suspended, which every handler refuses: it must ask to change.
        checker
            .Setup(x => x.CheckAsync(It.IsAny<int>(), It.IsAny<Guid>(), It.IsAny<long>(), It.Is<ScopeIntents>(i => i != ScopeIntents.Change), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ScopeAccess.Suspended);

        return checker.Object;
    }

    private static async Task<AsyncFakeRepository<Scope, long>> RepositoryWith(params Scope[] scopes)
    {
        var repository = new AsyncFakeRepository<Scope, long>();

        foreach (var scope in scopes)
        {
            await repository.CreateAsync(scope);
        }

        return repository;
    }

    private static Scope ExistingScope(Guid publicId, string name, Guid ownerPublicId, bool isDeleted = false)
    {
        // Bogus builds the owner person; only the fields the behavior depends on are pinned.
        var owner = new Bogus.Faker<Person>()
            .RuleFor(p => p.PublicId, _ => ownerPublicId)
            .Generate();

        return new Scope
        {
            PublicId = publicId,
            Name = name,
            Description = "Original description",
            IsDeleted = isDeleted,
            Owners = [new ScopeOwner { Person = owner }]
        };
    }

    [UnitFact]
    public async Task GivenExistingScopeAndUniqueName_WhenHandlingUpdateScope_ThenScopeIsUpdated()
    {
        // Given
        var id = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var repository = await RepositoryWith(ExistingScope(id, "Old Name", ownerId));
        var handler = new UpdateScopeCommandHandler(
            ValidValidator().Object, repository, InMemoryAtomicWrites.Instance,
            new AsyncFakeRepository<CustomerAccount, long>(), Ownership());
        var command = new UpdateScopeCommand { Id = id, Name = "New Name", Description = "New description" };

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.NotNull(output.Data);
        Assert.Equal("New Name", output.Data!.Name);
        Assert.Equal("New description", output.Data.Description);
        Assert.Equal([ownerId], output.Data.OwnerIds);
        Assert.Contains(ScopeMessages.ScopeUpdatedSuccessfully, output.Messages);
    }

    [UnitFact]
    public async Task GivenNullDescription_WhenHandlingUpdateScope_ThenDescriptionIsCleared()
    {
        // Given
        var id = Guid.NewGuid();
        var repository = await RepositoryWith(ExistingScope(id, "Old Name", Guid.NewGuid()));
        var handler = new UpdateScopeCommandHandler(
            ValidValidator().Object, repository, InMemoryAtomicWrites.Instance,
            new AsyncFakeRepository<CustomerAccount, long>(), Ownership());
        var command = new UpdateScopeCommand { Id = id, Name = "Old Name", Description = null };

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Null(output.Data!.Description);
    }

    [UnitFact]
    public async Task GivenNameUnchanged_WhenHandlingUpdateScope_ThenNoFalseConflict()
    {
        // Given a scope keeping its own name
        var id = Guid.NewGuid();
        var repository = await RepositoryWith(ExistingScope(id, "Same Name", Guid.NewGuid()));
        var handler = new UpdateScopeCommandHandler(
            ValidValidator().Object, repository, InMemoryAtomicWrites.Instance,
            new AsyncFakeRepository<CustomerAccount, long>(), Ownership());
        var command = new UpdateScopeCommand { Id = id, Name = "Same Name", Description = "Changed" };

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.True(output.Success);
        Assert.Equal("Changed", output.Data!.Description);
    }

    [UnitFact]
    public async Task GivenMissingScope_WhenHandlingUpdateScope_ThenReturnsScopeNotFound()
    {
        // Given an empty store
        var repository = await RepositoryWith();
        var handler = new UpdateScopeCommandHandler(
            ValidValidator().Object, repository, InMemoryAtomicWrites.Instance,
            new AsyncFakeRepository<CustomerAccount, long>(), Ownership());
        var command = new UpdateScopeCommand { Id = Guid.NewGuid(), Name = "New Name" };

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(ScopeMessages.ScopeNotFound, output.Errors);
    }

    [UnitFact]
    public async Task GivenLogicallyDeletedScope_WhenHandlingUpdateScope_ThenReturnsScopeNotFound()
    {
        // Given a scope that is logically deleted
        var id = Guid.NewGuid();
        var repository = await RepositoryWith(ExistingScope(id, "Old Name", Guid.NewGuid(), isDeleted: true));
        var handler = new UpdateScopeCommandHandler(
            ValidValidator().Object, repository, InMemoryAtomicWrites.Instance,
            new AsyncFakeRepository<CustomerAccount, long>(), Ownership());
        var command = new UpdateScopeCommand { Id = id, Name = "New Name" };

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(ScopeMessages.ScopeNotFound, output.Errors);
    }

    [UnitFact]
    public async Task GivenNameUsedByAnotherScope_WhenHandlingUpdateScope_ThenReturnsNameAlreadyExists()
    {
        // Given two scopes; the target will try to take the other's name
        var id = Guid.NewGuid();
        var repository = await RepositoryWith(
            ExistingScope(id, "Target", Guid.NewGuid()),
            ExistingScope(Guid.NewGuid(), "Taken", Guid.NewGuid()));
        var handler = new UpdateScopeCommandHandler(
            ValidValidator().Object, repository, InMemoryAtomicWrites.Instance,
            new AsyncFakeRepository<CustomerAccount, long>(), Ownership());
        var command = new UpdateScopeCommand { Id = id, Name = "Taken" };

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(ScopeMessages.NameAlreadyExists, output.Errors);
    }

    [UnitFact]
    public async Task GivenNameUsedByAnotherScopeDifferentCase_WhenHandlingUpdateScope_ThenReturnsNameAlreadyExists()
    {
        // Given two scopes; the target tries to take the other's name differing only by case
        // (name uniqueness is case-insensitive)
        var id = Guid.NewGuid();
        var repository = await RepositoryWith(
            ExistingScope(id, "Target", Guid.NewGuid()),
            ExistingScope(Guid.NewGuid(), "Taken", Guid.NewGuid()));
        var handler = new UpdateScopeCommandHandler(
            ValidValidator().Object, repository, InMemoryAtomicWrites.Instance,
            new AsyncFakeRepository<CustomerAccount, long>(), Ownership());
        var command = new UpdateScopeCommand { Id = id, Name = "TAKEN" };

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(ScopeMessages.NameAlreadyExists, output.Errors);
    }

    [UnitFact]
    public async Task GivenInvalidInput_WhenHandlingUpdateScope_ThenReturnsValidationError()
    {
        // Given a validator that reports a failure
        var validator = new Mock<IValidator<UpdateScopeCommand>>();
        validator
            .Setup(v => v.ValidateAsync(It.IsAny<UpdateScopeCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult([new ValidationFailure("Name", ScopeMessages.NameRequired)]));
        var repository = await RepositoryWith();
        var handler = new UpdateScopeCommandHandler(validator.Object, repository, InMemoryAtomicWrites.Instance,
            new AsyncFakeRepository<CustomerAccount, long>(), Ownership());
        var command = new UpdateScopeCommand { Id = Guid.NewGuid(), Name = string.Empty };

        // When
        var output = await handler.HandleAsync(command);

        // Then
        Assert.False(output.Success);
        Assert.Contains(ScopeMessages.NameRequired, output.Errors);
    }

    [UnitFact]
    public async Task GivenAScopeWithEmailLinks_WhenHandlingUpdateScope_ThenBothLinksSurvive()
    {
        // The links have their own endpoint precisely because this update replaces every field it
        // knows: a client that never heard of them must not erase them by renaming the scope.
        var id = Guid.NewGuid();
        var scope = ExistingScope(id, "Old Name", Guid.NewGuid());
        scope.EmailVerificationUrl = "https://app.test/verify-email";
        scope.PasswordResetUrl = "https://app.test/password-reset";
        var repository = await RepositoryWith(scope);
        var handler = new UpdateScopeCommandHandler(
            ValidValidator().Object, repository, InMemoryAtomicWrites.Instance,
            new AsyncFakeRepository<CustomerAccount, long>(), Ownership());

        var output = await handler.HandleAsync(new UpdateScopeCommand { Id = id, Name = "New Name" });

        Assert.True(output.Success);
        var stored = repository.Query().Single();
        Assert.Equal("https://app.test/verify-email", stored.EmailVerificationUrl);
        Assert.Equal("https://app.test/password-reset", stored.PasswordResetUrl);
        Assert.Equal("https://app.test/verify-email", output.Data!.EmailVerificationUrl);
        Assert.Equal("https://app.test/password-reset", output.Data.PasswordResetUrl);
    }

    [UnitFact]
    public async Task GivenTheScopeDeletedSinceTheRead_WhenHandlingUpdateScope_ThenReturnsScopeNotFound()
    {
        // Given another request that deletes the scope between this one's checks and its write (#205)
        var id = Guid.NewGuid();
        var scope = ExistingScope(id, "Old Name", Guid.NewGuid());
        var repository = await RepositoryWith(scope);
        var atomicWrites = new InMemoryAtomicWrites { BeforeScopeWrite = row => row.IsDeleted = true };
        var handler = new UpdateScopeCommandHandler(ValidValidator().Object, repository, atomicWrites,
            new AsyncFakeRepository<CustomerAccount, long>(), Ownership());

        // When
        var output = await handler.HandleAsync(new UpdateScopeCommand { Id = id, Name = "New Name" });

        // Then AF-03a answers, and the deleted scope keeps its name
        Assert.Equal([ScopeMessages.ScopeNotFound], output.Errors);
        Assert.Equal("Old Name", scope.Name);
        Assert.True(scope.IsDeleted);
    }

    // FR-BI-04: a Scope Admin changes a scope only when it is billed to the account they hold.

    [UnitTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenAScopeAdmin_WhenUpdating_ThenOnlyTheHolderOfTheAccountPayingForItSucceeds(bool holdsIt)
    {
        // Given
        var holder = new Person { Id = 1, PublicId = Guid.NewGuid(), RoleId = (long)Roles.ScopeAdmin };
        var accounts = new AsyncFakeRepository<CustomerAccount, long>();
        var account = new CustomerAccount { PersonId = holder.Id, Person = holder };
        await accounts.CreateAsync(account);
        var id = Guid.NewGuid();
        var scope = ExistingScope(id, "Shop", holder.PublicId);
        scope.CustomerAccountId = holdsIt ? account.Id : account.Id + 1;
        var handler = new UpdateScopeCommandHandler(
            ValidValidator().Object, await RepositoryWith(scope), InMemoryAtomicWrites.Instance, accounts, Ownership());

        // When
        var output = await handler.HandleAsync(new UpdateScopeCommand
        {
            Id = id,
            Name = "Renamed",
            ActingPersonId = holder.PublicId,
            ActingRole = (int)Roles.ScopeAdmin
        });

        // Then
        Assert.Equal(holdsIt, output.Success);
        Assert.Equal(holdsIt ? [] : [CustomerAccountMessages.NotAccountHolder], output.Errors);
    }
}
