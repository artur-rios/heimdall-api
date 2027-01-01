using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Input.Validation;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Data.Persistence;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Output;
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
///         A Google User created by a first sign-in through Google (UC-25) is a member too (#391), and is shown
///         the same four ways, without an invitation code and with one. <c>GOOGLE_USER.scope_id</c> is a foreign
///         key that cascades, so a hard delete left no row behind: it removed the new Google User with the scope,
///         but only the members it had read get a tombstone (NFR-21), and the caller had been answered a token.
///         A logical delete left the new Google User live in the deleted scope.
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

    // A Google User (#391): the first sign-in through Google (UC-25), which creates one

    /// <summary>The two ways a first sign-in through Google creates a Google User (FR-RI-23).</summary>
    public enum GoogleSignUps
    {
        /// <summary>No invitation code, in a scope open to self-registration: the Google User's insert alone.</summary>
        WithoutACode,

        /// <summary>An invitation code, spent with the Google User it creates, in one transaction (FR-RI-10).</summary>
        WithACode
    }

    [FunctionalTheory]
    [InlineData(GoogleSignUps.WithoutACode)]
    [InlineData(GoogleSignUps.WithACode)]
    public async Task GivenAHardDeleteThatHasReadTheScopesMembers_WhenAGoogleUserSignsUpInTheScope_ThenItIsRefusedAndNobodyIsCreated(
        GoogleSignUps kind)
    {
        // Given a scope, and its hard delete held once it has read the Google Users it will tombstone and remove
        var scope = await GoogleScopeAsync();
        var signUp = await GoogleSignUpAsync(kind, scope);
        var hold = new PauseAfter("SELECT", "FROM heimdall.google_user");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When somebody signs in through Google for the first time before the deletion removes anything
        var (deletion, answer, waited) = await LockWaits.OverlapAsync(
            db,
            hold,
            () => HardDeleteScope(held).HandleAsync(new HardDeleteScopeCommand { Id = scope.PublicId }),
            other,
            () => signUp.RunAsync(other));

        // Then the scope is gone and took nobody the deletion had not read: the sign-up waited for the deletion
        // and was answered as UC-25 answers for a scope that does not exist (AF-25b), with no token
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        Assert.False(await ScopeExistsAsync(scope));
        Assert.True(waited, "The sign-up never waited for the scope's lock.");
        Assert.Equal([AuthMessages.GoogleSignInUnavailable], answer.Errors);
        Assert.Null(answer.Data);
        Assert.Equal(0, deletion.Data!.GoogleUserCount);
        Assert.Null(await GoogleUserOfAsync(signUp));
    }

    [FunctionalTheory]
    [InlineData(GoogleSignUps.WithoutACode)]
    [InlineData(GoogleSignUps.WithACode)]
    public async Task GivenAGoogleSignUpNotYetCommitted_WhenTheScopeIsHardDeleted_ThenTheDeletionTombstonesAndRemovesTheGoogleUser(
        GoogleSignUps kind)
    {
        // Given a scope, and a first sign-in through Google held once its Google User is written
        var scope = await GoogleScopeAsync();
        var signUp = await GoogleSignUpAsync(kind, scope);
        var hold = new PauseAfter("INSERT INTO heimdall.google_user");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the scope is hard-deleted before the sign-up commits
        var (answer, deletion, waited) = await LockWaits.OverlapAsync(
            db,
            hold,
            () => signUp.RunAsync(held),
            other,
            () => HardDeleteScope(other).HandleAsync(new HardDeleteScopeCommand { Id = scope.PublicId }));

        // Then the Google User was created, and the deletion, which waited for it, read it among the scope's
        // members: it is tombstoned (NFR-21) and removed as one of them
        Assert.True(answer.Success, string.Join(" | ", answer.Errors));
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        Assert.True(waited, "The deletion never waited for the sign-up.");
        Assert.Equal(1, deletion.Data!.GoogleUserCount);
        Assert.False(await ScopeExistsAsync(scope));
        Assert.Null(await GoogleUserOfAsync(signUp));
        Assert.True(
            await IsTombstonedAsync(answer.Data!.AuditTargetId()!.Value),
            "The Google User went with its scope and left no tombstone.");
    }

    [FunctionalTheory]
    [InlineData(GoogleSignUps.WithoutACode)]
    [InlineData(GoogleSignUps.WithACode)]
    public async Task GivenALogicalDeleteThatHasMarkedTheScopesMembers_WhenAGoogleUserSignsUpInTheScope_ThenItIsRefusedAndNobodyIsCreated(
        GoogleSignUps kind)
    {
        // Given a scope, and its logical delete held once it has marked the Google Users it found
        var scope = await GoogleScopeAsync();
        var signUp = await GoogleSignUpAsync(kind, scope);
        var hold = new PauseAfter("UPDATE heimdall.google_user");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When somebody signs in through Google for the first time before the deletion commits
        var (deletion, answer, waited) = await LockWaits.OverlapAsync(
            db,
            hold,
            () => DeleteScope(held).HandleAsync(new DeleteScopeCommand { Id = scope.PublicId }),
            other,
            () => signUp.RunAsync(other));

        // Then the scope is deleted with no Google User in it: the sign-up waited for the deletion and was
        // answered as UC-25 answers for a deleted scope (AF-25b), with no token and its code, if any, unspent
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        Assert.True(waited, "The sign-up never waited for the scope's lock.");
        Assert.Equal([AuthMessages.GoogleSignInUnavailable], answer.Errors);
        Assert.Null(answer.Data);
        Assert.Null(await GoogleUserOfAsync(signUp));
        Assert.False(await AnyInvitationSpentAsync(scope), "The code was spent on a sign-up that was refused.");
    }

    [FunctionalTheory]
    [InlineData(GoogleSignUps.WithoutACode)]
    [InlineData(GoogleSignUps.WithACode)]
    public async Task GivenAGoogleSignUpNotYetCommitted_WhenTheScopeIsLogicallyDeleted_ThenTheDeletionMarksTheGoogleUser(
        GoogleSignUps kind)
    {
        // Given a scope, and a first sign-in through Google held once its Google User is written
        var scope = await GoogleScopeAsync();
        var signUp = await GoogleSignUpAsync(kind, scope);
        var hold = new PauseAfter("INSERT INTO heimdall.google_user");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the scope is logically deleted before the sign-up commits
        var (answer, deletion, waited) = await LockWaits.OverlapAsync(
            db,
            hold,
            () => signUp.RunAsync(held),
            other,
            () => DeleteScope(other).HandleAsync(new DeleteScopeCommand { Id = scope.PublicId }));

        // Then the Google User was created, and the deletion, which waited for it, marked it deleted with the scope
        Assert.True(answer.Success, string.Join(" | ", answer.Errors));
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        Assert.True(waited, "The deletion never waited for the sign-up.");
        Assert.Equal(1, deletion.Data!.GoogleUserCount);
        var stored = await GoogleUserOfAsync(signUp);
        Assert.NotNull(stored);
        Assert.True(stored.IsDeleted, "A live Google User was left in a logically deleted scope.");
        Assert.Equal((int)DeletionKinds.Administrative, stored.DeletionKind);
    }


    [FunctionalFact]
    public async Task GivenTheScopesLockHeldByAnotherRequest_WhenAReturningGoogleUserSignsIn_ThenTheyAreSignedInWithoutWaiting()
    {
        // Given a Google User of a scope, and the scope's lock held as a deletion or an owner change holds it
        var scope = await GoogleScopeAsync();
        var signIn = await GoogleSignUpAsync(GoogleSignUps.WithoutACode, scope);

        await using (var first = Runtime())
        {
            Assert.True((await signIn.RunAsync(first)).Success);
        }

        await using var holder = Runtime();
        await using var transaction = await holder.Database.BeginTransactionAsync();
        await new InvariantLocks(holder).LockAsync([scope.Id]);
        await using var other = Runtime();
        var pid = await LockWaits.OpenAndGetPidAsync(other);

        // When they sign in again, which creates nobody
        var run = signIn.RunAsync(other);
        var waited = await LockWaits.WaitUntilBlockedOrDoneAsync(db, pid, run);
        await transaction.RollbackAsync();
        var answer = await run;

        // Then the sign-in never asked for the scope's lock: only a sign-up, which adds a member, takes it (#391)
        Assert.False(waited, "A returning Google User's sign-in waited for the scope's lock.");
        Assert.True(answer.Success, string.Join(" | ", answer.Errors));
        Assert.Null(answer.Data!.AuditTargetId());
    }

    /// <summary>
    ///     One Google account's sign-in into a scope, over the context it is given: a sign-up the first time it runs.
    /// </summary>
    /// <param name="RunAsync">Runs it and answers what the caller is answered.</param>
    /// <param name="GoogleId">Google's <c>sub</c> of the account signing in, which no other test uses.</param>
    private sealed record GoogleSignUp(
        Func<AppDbContext, Task<DataOutput<GoogleSignInCommandOutput?>>> RunAsync, string GoogleId);

    /// <summary>
    ///     A Google account Google vouches for, new to the scope, with an open invitation to its address when the
    ///     sign-up is to present a code.
    /// </summary>
    private async Task<GoogleSignUp> GoogleSignUpAsync(GoogleSignUps kind, Scope scope)
    {
        var email = Seeds.UniqueEmail("google");
        var code = kind == GoogleSignUps.WithACode ? await SeedRegistrationInvitationAsync(scope, email) : null;
        var googleId = $"google-{Guid.NewGuid():N}";

        // A token of its own each time it runs, as Google issues them: one is accepted once (FR-GO-21).
        return new GoogleSignUp(
            context => GoogleUserInterleavedWriteTests.SignIn(context, new GoogleIdTokenPayload(
                googleId, email, EmailVerified: true, "Google Person", PictureUrl: null,
                TokenId: Guid.NewGuid().ToString("N"), ExpiresAt: DateTime.UtcNow.AddMinutes(5))).HandleAsync(
                new GoogleSignInCommand { ScopeId = scope.PublicId, IdToken = "stand-in", InvitationCode = code }),
            googleId);
    }

    /// <summary>A scope with Google sign-in on that takes a sign-up with a code and one without (FR-RI-23).</summary>
    private Task<Scope> GoogleScopeAsync() => Seeds.ScopeAsync(
        db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithInvites, GoogleSignInEnabled = true });

    /// <summary>The Google User the sign-up's account has, deleted or not; <c>null</c> when there is none.</summary>
    private async Task<GoogleUser?> GoogleUserOfAsync(GoogleSignUp signUp)
    {
        await using var context = db.CreateContext();
        return await context.GoogleUsers.IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(x => x.GoogleId == signUp.GoogleId);
    }

    /// <summary>Whether a hard delete left the Google User's tombstone (<c>ERASED_SUBJECT</c>, NFR-21).</summary>
    private async Task<bool> IsTombstonedAsync(Guid googleUserId)
    {
        await using var context = db.CreateContext();
        return await context.ErasedSubjects.AnyAsync(
            x => x.Id == googleUserId && x.Kind == (int)ErasedSubjectKinds.GoogleUser);
    }

    private async Task<bool> AnyInvitationSpentAsync(Scope scope)
    {
        await using var context = db.CreateContext();
        return await context.RegistrationInvitations.AnyAsync(x => x.ScopeId == scope.Id && x.UsedAt != null);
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
        new InvariantLocks(context),
        NullLogger<CreateUserCommandHandler>.Instance);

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
        public Task<LinkIssueResult> IssueAndSendAsync(Person person) => Task.FromResult(LinkIssueResult.Sent);

        public Task<LinkIssueResult> ReissueAndSendAsync(Person person) => Task.FromResult(LinkIssueResult.Sent);
    }

    /// <summary>UC-47's queue, which a registration with a code never reaches.</summary>
    private sealed class NoRegistrationQueue : IRegistrationQueue
    {
        public bool TryEnqueue(RegistrationRequest request) => false;
    }
}
