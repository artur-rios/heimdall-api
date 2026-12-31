using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Input.Validation;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Data.Persistence;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     A <c>User</c> written into a scope while the scope is being deleted (#384), against the real database and as
///     the runtime login. A hard delete (UC-05) reads the scope's members and then removes them and the scope; a
///     person created in between is not among them, <c>PERSON.scope_id</c> has no foreign key, and the scope's own
///     delete takes only their <c>SCOPE_USER</c> row: the person is left naming a scope that no longer exists. A
///     logical delete (UC-04) marks the members it finds, and leaves one created in between live in a deleted scope.
/// </summary>
/// <remarks>
///     <para>
///         The three requests that create a <c>User</c> are each shown both ways round: an administrator's creation
///         (UC-06 path a), the confirmation of a pending registration (UC-47, through UC-14) and a registration by
///         invitation code (UC-68). Whichever of the two requests comes second waits for the first on the scope's
///         lock and then sees what it did: the deletion takes the new person with it, or the creation finds the
///         scope gone and answers as its use case does for a scope that does not exist.
///     </para>
///     <para>
///         The overlap is made, not hoped for, with the interceptors of <see cref="LockOrderTests" />: the first
///         request is held inside its transaction (<see cref="PauseAfter" />), the second is started and runs
///         until PostgreSQL reports it waiting on a lock or until it finishes, and then the first goes on.
///     </para>
/// </remarks>
[Collection(nameof(FunctionalCollection))]
public class OrphanedScopeMemberTests(PostgresFixture db)
{
    /// <summary>The requests that create a <c>User</c> in a scope.</summary>
    public enum MemberWriters
    {
        /// <summary>UC-06 path a: an administrator creates the user.</summary>
        Creation,

        /// <summary>UC-47, through UC-14: a pending registration's link is followed with its password.</summary>
        Confirmation,

        /// <summary>UC-68: a registration that presents an invitation code.</summary>
        Redemption
    }

    [FunctionalTheory]
    [InlineData(MemberWriters.Creation)]
    [InlineData(MemberWriters.Confirmation)]
    [InlineData(MemberWriters.Redemption)]
    public async Task GivenAHardDeleteThatHasReadTheScopesMembers_WhenAUserIsWrittenIntoTheScope_ThenItIsRefusedAndNoPersonIsLeft(
        MemberWriters kind)
    {
        // Given a scope, and its hard delete held once it has read the members it will remove
        var scope = await OpenScopeAsync();
        var writer = await WriterAsync(kind, scope);
        var hold = new PauseAfter("SELECT", "FROM heimdall.person");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When a user is written into the scope before the deletion removes anything
        var (deletion, refusal, waited) = await LockWaits.OverlapAsync(
            db,
            hold,
            () => HardDeleteScope(held).HandleAsync(new HardDeleteScopeCommand { Id = scope.PublicId }),
            other,
            () => writer.RunAsync(other));

        // Then the scope is gone with nobody left naming it: the writer waited for the deletion and was answered
        // as its use case answers for a scope that does not exist
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        Assert.False(await ScopeExistsAsync(scope));
        Assert.False(await AnyPersonNamesAsync(scope), "A person was left naming a scope that no longer exists.");
        Assert.True(waited, "The writer never waited for the scope's lock.");
        Assert.Equal(writer.ScopeGone, refusal);
    }

    [FunctionalTheory]
    [InlineData(MemberWriters.Creation)]
    [InlineData(MemberWriters.Confirmation)]
    [InlineData(MemberWriters.Redemption)]
    public async Task GivenAUserWrittenIntoAScopeAndNotYetCommitted_WhenTheScopeIsHardDeleted_ThenTheDeletionTakesThePerson(
        MemberWriters kind)
    {
        // Given a scope, and the creation of a user in it held once the person and their membership are written
        var scope = await OpenScopeAsync();
        var writer = await WriterAsync(kind, scope);
        var hold = new PauseAfter("INSERT INTO heimdall.scope_user");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the scope is hard-deleted before the creation commits
        var (refusal, deletion, waited) = await LockWaits.OverlapAsync(
            db,
            hold,
            () => writer.RunAsync(held),
            other,
            () => HardDeleteScope(other).HandleAsync(new HardDeleteScopeCommand { Id = scope.PublicId }));

        // Then the user was created, and the deletion, which waited for it, removed the person as a member
        Assert.Null(refusal);
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        Assert.False(await ScopeExistsAsync(scope));
        Assert.False(await AnyPersonNamesAsync(scope), "A person was left naming a scope that no longer exists.");
        Assert.Equal(1, deletion.Data!.UserCount);
        Assert.True(waited, "The deletion never waited for the creation.");
    }

    [FunctionalTheory]
    [InlineData(MemberWriters.Creation)]
    [InlineData(MemberWriters.Confirmation)]
    [InlineData(MemberWriters.Redemption)]
    public async Task GivenALogicalDeleteThatHasMarkedTheScopesMembers_WhenAUserIsWrittenIntoTheScope_ThenItIsRefusedAndNoLivePersonIsLeft(
        MemberWriters kind)
    {
        // Given a scope, and its logical delete held once it has marked the members it found
        var scope = await OpenScopeAsync();
        var writer = await WriterAsync(kind, scope);
        var hold = new PauseAfter("UPDATE heimdall.person");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When a user is written into the scope before the deletion commits
        var (deletion, refusal, waited) = await LockWaits.OverlapAsync(
            db,
            hold,
            () => DeleteScope(held).HandleAsync(new DeleteScopeCommand { Id = scope.PublicId }),
            other,
            () => writer.RunAsync(other));

        // Then the scope is deleted with no live member: the writer waited for the deletion and was answered as
        // its use case answers for a deleted scope
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        Assert.False(await AnyLivePersonNamesAsync(scope), "A live person was left in a logically deleted scope.");
        Assert.True(waited, "The writer never waited for the scope's lock.");
        Assert.Equal(writer.ScopeGone, refusal);
        Assert.False(await AnyPersonNamesAsync(scope));
    }

    [FunctionalTheory]
    [InlineData(MemberWriters.Creation)]
    [InlineData(MemberWriters.Confirmation)]
    [InlineData(MemberWriters.Redemption)]
    public async Task GivenAUserWrittenIntoAScopeAndNotYetCommitted_WhenTheScopeIsLogicallyDeleted_ThenTheDeletionMarksThePerson(
        MemberWriters kind)
    {
        // Given a scope, and the creation of a user in it held once the person and their membership are written
        var scope = await OpenScopeAsync();
        var writer = await WriterAsync(kind, scope);
        var hold = new PauseAfter("INSERT INTO heimdall.scope_user");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the scope is logically deleted before the creation commits
        var (refusal, deletion, waited) = await LockWaits.OverlapAsync(
            db,
            hold,
            () => writer.RunAsync(held),
            other,
            () => DeleteScope(other).HandleAsync(new DeleteScopeCommand { Id = scope.PublicId }));

        // Then the user was created, and the deletion, which waited for it, marked the person deleted with the scope
        Assert.Null(refusal);
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        Assert.False(await AnyLivePersonNamesAsync(scope), "A live person was left in a logically deleted scope.");
        Assert.Equal(1, deletion.Data!.UserCount);
        Assert.True(waited, "The deletion never waited for the creation.");
    }

    /// <summary>
    ///     One request that creates a <c>User</c> in a scope, over the context it is given.
    /// </summary>
    /// <param name="RunAsync">Runs it and answers the message it was refused with, or <c>null</c> when it created the user.</param>
    /// <param name="ScopeGone">What its use case answers when the scope does not exist or is logically deleted.</param>
    private sealed record Writer(Func<AppDbContext, Task<string?>> RunAsync, string ScopeGone);

    private async Task<Writer> WriterAsync(MemberWriters kind, Scope scope)
    {
        switch (kind)
        {
            case MemberWriters.Creation:
                // AF-06b: 404 "Scope not found."
                return new Writer(
                    async context => (await CreateUser(context).HandleAsync(new CreateUserCommand
                    {
                        ScopeId = scope.PublicId,
                        Name = "Created Person",
                        Email = Seeds.UniqueEmail("created"),
                        Password = Seeds.Password,
                        ActingRole = (int)Roles.SystemAdmin,
                        ActingPersonId = Guid.NewGuid()
                    })).Errors.FirstOrDefault(),
                    PersonMessages.ScopeNotFound);

            case MemberWriters.Confirmation:
                // AF-47f, as UC-14's AF-14c: 400 "Invalid token."
                var token = await SeedPendingRegistrationAsync(scope);

                return new Writer(
                    async context => (await VerifyEmail(context).HandleAsync(
                        new VerifyEmailCommand { Token = token, Password = Seeds.Password })).Errors.FirstOrDefault(),
                    AuthMessages.TokenInvalid);

            default:
                // AF-68a: 403 "This instance is not accepting new accounts."
                var email = Seeds.UniqueEmail("invited");
                var code = await SeedRegistrationInvitationAsync(scope, email);

                return new Writer(
                    async context => (await Register(context).HandleAsync(new RegisterCommand
                    {
                        ScopeId = scope.PublicId,
                        Name = "Invited Person",
                        Email = email,
                        Password = Seeds.Password,
                        InvitationCode = code
                    })).Errors.FirstOrDefault(),
                    AuthMessages.RegistrationUnavailable);
        }
    }

    /// <summary>A scope that takes a registration with a code and one without (FR-RI-02).</summary>
    private Task<Scope> OpenScopeAsync() =>
        Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithInvites });

    private async Task<bool> ScopeExistsAsync(Scope scope)
    {
        await using var context = db.CreateContext();
        return await context.Scopes.IgnoreQueryFilters().AnyAsync(x => x.Id == scope.Id);
    }

    /// <summary>Whether a person, deleted or not, carries the scope's id (<c>PERSON.scope_id</c>).</summary>
    private async Task<bool> AnyPersonNamesAsync(Scope scope)
    {
        await using var context = db.CreateContext();
        return await context.Persons.IgnoreQueryFilters().AnyAsync(x => x.ScopeId == scope.Id);
    }

    private async Task<bool> AnyLivePersonNamesAsync(Scope scope)
    {
        await using var context = db.CreateContext();
        return await context.Persons.IgnoreQueryFilters().AnyAsync(x => x.ScopeId == scope.Id && !x.IsDeleted);
    }

    private async Task<string> SeedPendingRegistrationAsync(Scope scope)
    {
        var token = SingleUseToken.New();
        var credentials = Seeds.Credentials();

        await using var context = db.CreateContext();
        context.PendingRegistrations.Add(new PendingRegistration
        {
            ScopeId = scope.Id,
            Name = "Pending Person",
            Email = Seeds.UniqueEmail("pending"),
            PasswordHash = credentials.Hash,
            Salt = credentials.Salt,
            TokenHash = SingleUseTokenHash.Of(token),
            ExpiresAt = DateTime.UtcNow.AddHours(1),
            CreatedAt = DateTime.UtcNow
        });
        await context.SaveChangesAsync();

        return token;
    }

    /// <summary>An open invitation to the scope for <paramref name="email" />; answers its code.</summary>
    private async Task<string> SeedRegistrationInvitationAsync(Scope scope, string email)
    {
        var code = InvitationCode.New();

        await using var context = db.CreateContext();
        context.RegistrationInvitations.Add(new RegistrationInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scope.Id,
            Kind = RegistrationInvitationKinds.ScopeUser,
            Email = email,
            CodeHash = code.Hash,
            CreatedAt = DateTime.UtcNow.AddMinutes(-10),
            ExpiresAt = DateTime.UtcNow.AddDays(7)
        });
        await context.SaveChangesAsync();

        return code.Display;
    }

    private AppDbContext Runtime(params IInterceptor[] interceptors) =>
        PostgresFixture.CreateContext(db.RuntimeConnectionString, interceptors);

    private static CreateUserCommandHandler CreateUser(AppDbContext context) => new(
        new CreateUserCommandValidator(),
        new EfRepository<Scope, long>(context),
        new EfRepository<Person, long>(context),
        new EfRepository<GoogleUser, long>(context),
        new EfRepository<Person, long>(context),
        new ScopeOwnershipChecker(new EfRepository<Person, long>(context)),
        new NoVerificationEmail(),
        TestCustomerLimits.For(context),
        new WriteTransactions(context),
        new InvariantLocks(context));

    private static VerifyEmailCommandHandler VerifyEmail(AppDbContext context)
    {
        var pending = new EfRepository<PendingRegistration, long>(context);
        var persons = new EfRepository<Person, long>(context);

        return new VerifyEmailCommandHandler(
            new VerifyEmailCommandValidator(),
            new EfRepository<EmailVerificationToken, long>(context),
            new EfRepository<EmailVerificationToken, long>(context),
            new AtomicWrites(context),
            new PendingRegistrationConfirmer(pending, pending, persons,
                new EfRepository<GoogleUser, long>(context), persons, new AtomicWrites(context),
                new WriteTransactions(context), NullLogger<PendingRegistrationConfirmer>.Instance,
                TestCustomerLimits.For(context), new EfRepository<Scope, long>(context), new InvariantLocks(context)),
            new WriteTransactions(context),
            NullLogger<VerifyEmailCommandHandler>.Instance);
    }

    private static RegisterCommandHandler Register(AppDbContext context) => new(
        new RegisterCommandValidator(),
        new EfRepository<Scope, long>(context),
        new NoRegistrationQueue(),
        new EfRepository<Person, long>(context),
        new EfRepository<GoogleUser, long>(context),
        new EfRepository<Person, long>(context),
        new InvitationRedemption(
            new RegistrationInvitations(context), new WriteTransactions(context), new InvariantLocks(context)),
        TestCustomerLimits.For(context));

    private static HardDeleteScopeCommandHandler HardDeleteScope(AppDbContext context) => new(
        new EfRepository<Scope, long>(context),
        new EfRepository<Scope, long>(context),
        new EfRepository<Person, long>(context),
        new EfRepository<GoogleUser, long>(context),
        new EfRepository<Application, long>(context),
        new EfRepository<ScopePermission, long>(context),
        new ErasedSubjects(context),
        new ScopeCascades(context),
        new WriteTransactions(context),
        new InvariantLocks(context),
        TestCustomerScopeCascade.For(context));

    private static DeleteScopeCommandHandler DeleteScope(AppDbContext context) => new(
        new EfRepository<Scope, long>(context),
        new AtomicWrites(context),
        new EfRepository<Person, long>(context),
        new EfRepository<GoogleUser, long>(context),
        new EfRepository<Application, long>(context),
        new ScopeCascades(context),
        new WriteTransactions(context),
        new InvariantLocks(context),
        new EfRepository<CustomerAccount, long>(context),
        new ScopeOwnershipChecker(new EfRepository<Person, long>(context)));

    /// <summary>The verification email of a created user (UC-06 step 6), which these tests are not about.</summary>
    private sealed class NoVerificationEmail : IEmailVerificationService
    {
        public Task IssueAndSendAsync(Person person) => Task.CompletedTask;
    }

    /// <summary>UC-47's queue, which a registration with a code never reaches.</summary>
    private sealed class NoRegistrationQueue : IRegistrationQueue
    {
        public bool TryEnqueue(RegistrationRequest request) => false;
    }
}
