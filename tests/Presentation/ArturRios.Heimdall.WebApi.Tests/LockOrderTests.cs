using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Input.Validation;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Data.Persistence;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Hashing;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     Two transactions that write the same rows, each holding its first lock before either asks for its second,
///     against the real database and as the runtime login (#260): both must finish. Taken in opposite orders, the
///     locks leave each transaction waiting for the other, and PostgreSQL ends one of them with <c>40P01</c>.
/// </summary>
/// <remarks>
///     <para>
///         The overlap is made, not hoped for. The first request runs until it has taken its first lock and is
///         held there (<see cref="PauseAfter" />). The second is then started, and the test waits until
///         PostgreSQL reports it blocked on a lock before letting the first go on to its second lock. With the
///         two orders opposed, the second is by then holding what the first asks for next, and one of them
///         fails after <c>deadlock_timeout</c>; with one order (<c>IScopeCascades</c>), the second waits holding
///         nothing the first needs, the first commits, and the second goes on.
///     </para>
///     <para>
///         Each request has its own context and connection, as two API requests do, and connects as the
///         runtime login, so the tests also show that login may run the deletes the order added.
///     </para>
/// </remarks>
[Collection(nameof(FunctionalCollection))]
public class LockOrderTests(PostgresFixture db)
{
    private const string EmailCode = "135790";

    [FunctionalFact]
    public async Task GivenAResetHoldingItsToken_WhenTheMembersScopeIsHardDeleted_ThenBothFinish()
    {
        // Given a member with a reset link, and a reset held once it has spent the link
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        var token = await SeedResetTokenAsync(member);
        var hold = new PauseAfter("UPDATE heimdall.password_reset_token");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the scope is hard-deleted while the reset is about to write the person
        var (reset, deletion, blocked) = await OverlapAsync(
            hold,
            () => ResetPassword(held).HandleAsync(new ResetPasswordCommand { Token = token, NewPassword = "N3w-Passw0rd!" }),
            other,
            () => HardDeleteScope(other).HandleAsync(new HardDeleteScopeCommand { Id = scope.PublicId }));

        // Then the deletion waited for the link, the reset went through, and the scope and its member are gone
        Assert.True(blocked);
        Assert.True(reset.Success, string.Join(" | ", reset.Errors));
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        await AssertGoneAsync(scope, member);
    }

    [FunctionalFact]
    public async Task GivenAVerificationHoldingItsToken_WhenTheMembersScopeIsHardDeleted_ThenBothFinish()
    {
        // Given a member with a verification link, and a verification held once it has spent the link
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope, EmailVerified = false });
        var token = await SeedVerificationTokenAsync(member);
        var hold = new PauseAfter("UPDATE heimdall.email_verification_token");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the scope is hard-deleted while the verification is about to write the person
        var (verification, deletion, blocked) = await OverlapAsync(
            hold,
            () => VerifyEmail(held).HandleAsync(new VerifyEmailCommand { Token = token }),
            other,
            () => HardDeleteScope(other).HandleAsync(new HardDeleteScopeCommand { Id = scope.PublicId }));

        // Then
        Assert.True(blocked);
        Assert.True(verification.Success, string.Join(" | ", verification.Errors));
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        await AssertGoneAsync(scope, member);
    }

    [FunctionalFact]
    public async Task GivenATwoFactorConfirmationHoldingItsEmailCode_WhenTheMembersScopeIsHardDeleted_ThenBothFinish()
    {
        // Given a member with a pending email second factor, and a confirmation held once it has spent the code
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        await SeedPendingTwoFactorAsync(member, emailEnabled: true);
        var hold = new PauseAfter("UPDATE heimdall.two_factor_email_code", "SET used");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the scope is hard-deleted while the confirmation is about to write its other rows
        var (confirmation, deletion, blocked) = await OverlapAsync(
            hold,
            () => ConfirmTwoFactor(held).HandleAsync(
                new ConfirmTwoFactorAuthCommand { ActingPersonId = member.PublicId, EmailCode = EmailCode }),
            other,
            () => HardDeleteScope(other).HandleAsync(new HardDeleteScopeCommand { Id = scope.PublicId }));

        // Then
        Assert.True(blocked);
        Assert.True(confirmation.Success, string.Join(" | ", confirmation.Errors));
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        await AssertGoneAsync(scope, member);
    }

    [FunctionalFact]
    public async Task GivenATwoFactorConfirmationHoldingItsEmailCode_WhenThePersonIsHardDeleted_ThenBothFinish()
    {
        // Given a person with a pending email second factor, and a confirmation held once it has spent the code
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        await SeedPendingTwoFactorAsync(person, emailEnabled: true);
        var hold = new PauseAfter("UPDATE heimdall.two_factor_email_code", "SET used");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the person is hard-deleted while the confirmation is about to write its other rows
        var (confirmation, deletion, blocked) = await OverlapAsync(
            hold,
            () => ConfirmTwoFactor(held).HandleAsync(
                new ConfirmTwoFactorAuthCommand { ActingPersonId = person.PublicId, EmailCode = EmailCode }),
            other,
            () => HardDeletePerson(other).HandleAsync(
                new HardDeletePersonCommand { Id = person.PublicId, ActingPersonId = Guid.NewGuid() }));

        // Then
        Assert.True(blocked);
        Assert.True(confirmation.Success, string.Join(" | ", confirmation.Errors));
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        await AssertGoneAsync(person);
    }

    [FunctionalFact]
    public async Task GivenAnAppOnlyTwoFactorConfirmationHoldingItsFirstLock_WhenThePersonIsHardDeleted_ThenBothFinish()
    {
        // Given a person with a pending authenticator-app second factor, and a confirmation held after the
        // first write of its transaction
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        await SeedPendingTwoFactorAsync(person, emailEnabled: false);
        var hold = PauseAfter.FirstWriteInTransaction();
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the person is hard-deleted while the confirmation is about to write its other rows
        var (confirmation, deletion, blocked) = await OverlapAsync(
            hold,
            () => ConfirmTwoFactor(held).HandleAsync(
                new ConfirmTwoFactorAuthCommand { ActingPersonId = person.PublicId, AppCode = "000000" }),
            other,
            () => HardDeletePerson(other).HandleAsync(
                new HardDeletePersonCommand { Id = person.PublicId, ActingPersonId = Guid.NewGuid() }));

        // Then
        Assert.True(blocked);
        Assert.True(confirmation.Success, string.Join(" | ", confirmation.Errors));
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        await AssertGoneAsync(person);
    }

    [FunctionalFact]
    public async Task GivenAPersonHardDeleteHoldingTheirApplication_WhenTheirScopeIsDeleted_ThenBothFinish()
    {
        // Given a member who owns an application of the scope — a state the API no longer produces (FR-AP-03)
        // but the schema allows — and their hard delete held once it has deleted the application
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        await SeedApplicationAsync(scope, member);
        var hold = new PauseAfter("DELETE FROM heimdall.application");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the scope is logically deleted while the hard delete is about to delete the person
        var (hardDelete, deletion, blocked) = await OverlapAsync(
            hold,
            () => HardDeletePerson(held).HandleAsync(
                new HardDeletePersonCommand { Id = member.PublicId, ActingPersonId = Guid.NewGuid() }),
            other,
            () => DeleteScope(other).HandleAsync(new DeleteScopeCommand { Id = scope.PublicId }));

        // Then the cascade waited at the application, and both went through
        Assert.True(blocked);
        Assert.True(hardDelete.Success, string.Join(" | ", hardDelete.Errors));
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        await AssertGoneAsync(member);
    }

    [FunctionalFact]
    public async Task GivenAConfirmationHoldingItsPendingRegistration_WhenTheScopeIsHardDeleted_ThenBothFinish()
    {
        // Given a pending registration, and its confirmation held once it has claimed the row
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites });
        var tokenHash = await SeedPendingRegistrationAsync(scope);
        var hold = new PauseAfter("DELETE FROM heimdall.pending_registration");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the scope is hard-deleted while the confirmation is about to create the person in it
        var (confirmation, deletion, blocked) = await OverlapAsync(
            hold,
            () => Confirmer(held).ConfirmAsync(tokenHash, Seeds.Password, DateTime.UtcNow),
            other,
            () => HardDeleteScope(other).HandleAsync(new HardDeleteScopeCommand { Id = scope.PublicId }));

        // Then the deletion waited for the claim, and both went through
        Assert.True(blocked);
        Assert.Equal(PendingRegistrationOutcome.Confirmed, confirmation.Outcome);
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        await AssertGoneAsync(scope);
    }

    [FunctionalFact]
    public async Task GivenAnAcceptanceHoldingItsOwnerInvitation_WhenTheScopeIsHardDeleted_ThenBothFinish()
    {
        // Given an open owner invitation, and its acceptance held once it has ended the invitation
        var scope = await Seeds.ScopeAsync(db);
        var invitee = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        var invitation = await SeedOwnerInvitationAsync(scope, invitee);
        var hold = new PauseAfter("UPDATE heimdall.scope_owner_invitation");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the scope is hard-deleted while the acceptance is about to write the ownership
        var (accepted, deletion, blocked) = await OverlapAsync(
            hold,
            () => new ScopeOwnerInvitations(held).TryAcceptAsync(invitation, DateTime.UtcNow),
            other,
            () => HardDeleteScope(other).HandleAsync(new HardDeleteScopeCommand { Id = scope.PublicId }));

        // Then the deletion waited for the invitation, and both went through
        Assert.True(blocked);
        Assert.True(accepted);
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        await AssertGoneAsync(scope);
    }

    [FunctionalFact]
    public async Task GivenAnAcceptanceHoldingItsOwnerInvitation_WhenTheInviteeIsHardDeleted_ThenBothFinish()
    {
        // Given an open owner invitation, and its acceptance held once it has ended the invitation. The scope
        // keeps another owner, so the invitee's deletion is not refused once the ownership is written.
        var scope = await Seeds.ScopeAsync(db);
        await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [scope] });
        var invitee = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        var invitation = await SeedOwnerInvitationAsync(scope, invitee);
        var hold = new PauseAfter("UPDATE heimdall.scope_owner_invitation");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the invitee is hard-deleted while the acceptance is about to write the ownership
        var (accepted, deletion, blocked) = await OverlapAsync(
            hold,
            () => new ScopeOwnerInvitations(held).TryAcceptAsync(invitation, DateTime.UtcNow),
            other,
            () => HardDeletePerson(other).HandleAsync(
                new HardDeletePersonCommand { Id = invitee.PublicId, ActingPersonId = Guid.NewGuid() }));

        // Then the deletion waited for the invitation, and both went through
        Assert.True(blocked);
        Assert.True(accepted);
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        await AssertGoneAsync(invitee);
    }

    [FunctionalFact]
    public async Task GivenARegistrationHoldingItsNewMember_WhenTheScopeIsHardDeleted_ThenBothFinish()
    {
        // Given an invitation one of the scope's applications sent, and its redemption held once it has
        // created the person in the scope
        var scope = await Seeds.ScopeAsync(db);
        var owner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [scope] });
        var application = await SeedApplicationAsync(scope, owner);
        var email = Seeds.UniqueEmail("invited");
        var invitationId = await SeedRegistrationInvitationAsync(scope, email, application);
        var hold = new PauseAfter("INSERT INTO heimdall.scope_user");
        await using var held = Runtime(hold);
        await using var other = Runtime();
        var invitation = await held.RegistrationInvitations.SingleAsync(x => x.Id == invitationId);
        var persons = new EfRepository<Person, long>(held);
        var person = NewMember(scope, email);

        // When the scope is hard-deleted while the redemption is about to spend the invitation
        var (failure, deletion, blocked) = await OverlapAsync(
            hold,
            () => new InvitationRedemption(new RegistrationInvitations(held), new WriteTransactions(held)).RedeemAsync(
                invitation, email,
                async _ => (await persons.CreateAsync(person)).Success ? (true, person.PublicId, null) : (false, null, null),
                DateTime.UtcNow),
            other,
            () => HardDeleteScope(other).HandleAsync(new HardDeleteScopeCommand { Id = scope.PublicId }));

        // Then the deletion waited for the redemption, and both went through
        Assert.True(blocked);
        Assert.Null(failure);
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        await AssertGoneAsync(scope);
    }

    [FunctionalFact]
    public async Task GivenANewCodeHoldingTheEarlierInvitation_WhenItsSenderIsHardDeleted_ThenBothFinish()
    {
        // Given an open invitation a System Admin sent, and a second one to the same address, from the same
        // sender, held once it has revoked the first (FR-RI-08)
        var scope = await Seeds.ScopeAsync(db);
        var sender = await Seeds.PersonAsync(db, Roles.SystemAdmin);
        var email = Seeds.UniqueEmail("invited");
        await SeedRegistrationInvitationAsync(scope, email, sentBy: sender);
        var hold = new PauseAfter("UPDATE heimdall.registration_invitation");
        await using var held = Runtime(hold);
        await using var other = Runtime();
        var now = DateTime.UtcNow;

        // When the sender is hard-deleted while the new invitation is about to be stored, naming them
        var (opened, deletion, blocked) = await OverlapAsync(
            hold,
            () => new RegistrationInvitations(held).OpenAsync(
                scope.Id, email, InvitationCode.New().Hash, sender.Id, now, now.AddDays(7),
                RegistrationInvitationKinds.ScopeUser),
            other,
            () => HardDeletePerson(other).HandleAsync(
                new HardDeletePersonCommand { Id = sender.PublicId, ActingPersonId = Guid.NewGuid() }));

        // Then the deletion waited for the earlier invitation, and both went through
        Assert.True(blocked);
        Assert.Equal(email, opened.Email);
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        await AssertGoneAsync(sender);
    }

    [FunctionalFact]
    public async Task GivenANewCodeHoldingTheEarlierInvitation_WhenItsSendingApplicationIsHardDeleted_ThenBothFinish()
    {
        // Given an open invitation an application sent, and a second one to the same address, from the same
        // application, held once it has revoked the first (FR-RI-08)
        var scope = await Seeds.ScopeAsync(db);
        var owner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [scope] });
        var application = await SeedApplicationAsync(scope, owner);
        var email = Seeds.UniqueEmail("invited");
        await SeedRegistrationInvitationAsync(scope, email, application);
        var hold = new PauseAfter("UPDATE heimdall.registration_invitation");
        await using var held = Runtime(hold);
        await using var other = Runtime();
        var now = DateTime.UtcNow;

        // When the application is hard-deleted while the new invitation is about to be stored, naming it
        var (opened, deletion, blocked) = await OverlapAsync(
            hold,
            () => new RegistrationInvitations(held).OpenAsync(
                scope.Id, email, InvitationCode.New().Hash, null, now, now.AddDays(7),
                RegistrationInvitationKinds.ScopeUser, invitedByApplicationId: application.Id),
            other,
            () => HardDeleteApplication(other).HandleAsync(
                new HardDeleteApplicationCommand { ScopeId = scope.PublicId, Id = application.PublicId }));

        // Then the deletion waited for the earlier invitation, and both went through
        Assert.True(blocked);
        Assert.Equal(email, opened.Email);
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        await using var context = db.CreateContext();
        Assert.False(await context.Applications.IgnoreQueryFilters().AnyAsync(x => x.Id == application.Id));
    }

    [FunctionalFact]
    public async Task GivenAScopeWithEveryKindOfRow_WhenHardDeletingIt_ThenDependentsGoBeforeWhatTheyDependOn()
    {
        // Given a scope with a member who holds tokens and a second factor, a Google User, an application, a
        // pending registration and both kinds of invitation
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites });
        var owner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [scope] });
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        var application = await SeedApplicationAsync(scope, owner);
        await SeedResetTokenAsync(member);
        await SeedVerificationTokenAsync(member);
        await SeedPendingTwoFactorAsync(member, emailEnabled: true);
        await SeedGoogleUserAsync(scope);
        await SeedPendingRegistrationAsync(scope);
        await SeedRegistrationInvitationAsync(scope, Seeds.UniqueEmail("invited"), application);
        await SeedOwnerInvitationAsync(scope, await Seeds.PersonAsync(db, Roles.ScopeAdmin));
        var log = new CommandLog();

        // When
        await using (var context = Runtime(log))
        {
            var output = await HardDeleteScope(context).HandleAsync(new HardDeleteScopeCommand { Id = scope.PublicId });

            Assert.True(output.Success, string.Join(" | ", output.Errors));
        }

        // Then each kind of row is written by a statement of its own, in the order IScopeCascades states
        AssertInOrder(log,
            "DELETE FROM heimdall.pending_registration",
            "DELETE FROM heimdall.registration_invitation",
            "UPDATE heimdall.registration_invitation",
            "DELETE FROM heimdall.application",
            "DELETE FROM heimdall.password_reset_token",
            "DELETE FROM heimdall.email_verification_token",
            "DELETE FROM heimdall.two_factor_auth",
            "DELETE FROM heimdall.scope_owner_invitation",
            "DELETE FROM heimdall.google_user",
            "DELETE FROM heimdall.person",
            "DELETE FROM heimdall.scope");
        await AssertGoneAsync(scope, member);
    }

    [FunctionalFact]
    public async Task GivenAScopeWithMembers_WhenDeletingIt_ThenItsApplicationsAreMarkedBeforeItsIdentities()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db);
        var owner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [scope] });
        await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        await SeedApplicationAsync(scope, owner);
        await SeedGoogleUserAsync(scope);
        var log = new CommandLog();

        // When
        await using (var context = Runtime(log))
        {
            var output = await DeleteScope(context).HandleAsync(new DeleteScopeCommand { Id = scope.PublicId });

            Assert.True(output.Success, string.Join(" | ", output.Errors));
        }

        // Then
        AssertInOrder(log,
            "UPDATE heimdall.application",
            "UPDATE heimdall.google_user",
            "UPDATE heimdall.person");
    }

    /// <summary>
    ///     Runs <paramref name="first" /> until <paramref name="hold" /> holds it, starts <paramref name="second" />
    ///     and waits until the database reports it blocked on a lock (or it finished), then lets the first go and
    ///     waits for both. A deadlock surfaces here: as the exception of whichever PostgreSQL ended.
    /// </summary>
    private async Task<(TFirst First, TSecond Second, bool Blocked)> OverlapAsync<TFirst, TSecond>(
        PauseAfter hold, Func<Task<TFirst>> first, AppDbContext secondContext, Func<Task<TSecond>> second)
    {
        var secondPid = await LockWaits.OpenAndGetPidAsync(secondContext);
        var firstRun = first();

        // Either the hold is reached, or the first request ended early, which the awaits below report.
        await Task.WhenAny(hold.Reached, firstRun).WaitAsync(TimeSpan.FromSeconds(30));

        var secondRun = second();
        var blocked = await LockWaits.WaitUntilBlockedOrDoneAsync(db, secondPid, secondRun);
        hold.Resume();

        // Both are awaited before either result is read, so neither is left running on a context being disposed.
        await Task.WhenAll(firstRun, secondRun);

        return (await firstRun, await secondRun, blocked);
    }

    /// <summary>
    ///     Asserts each statement — a verb and its table — starts some command of the log, each first one after
    ///     the one before it.
    /// </summary>
    private static void AssertInOrder(CommandLog log, params string[] statements)
    {
        var commands = log.Commands.ToList();
        var positions = statements
            .Select(statement => commands.FindIndex(command => StartsWithTable(command, statement)))
            .ToList();

        Assert.All(statements.Zip(positions), pair => Assert.True(pair.Second >= 0, $"No command starts with '{pair.First}'."));
        Assert.Equal(positions.Order(), positions);
    }

    /// <summary>Whether the command starts with the statement and its table's name ends there: <c>scope</c>, not <c>scope_owner</c>.</summary>
    private static bool StartsWithTable(string command, string statement) =>
        command.StartsWith(statement, StringComparison.OrdinalIgnoreCase) &&
        (command.Length == statement.Length || !(char.IsLetterOrDigit(command[statement.Length]) || command[statement.Length] == '_'));

    private async Task AssertGoneAsync(Scope scope, Person? member = null)
    {
        await using var check = db.CreateContext();
        Assert.False(await check.Scopes.AnyAsync(x => x.Id == scope.Id));

        if (member is not null)
        {
            Assert.False(await check.Persons.AnyAsync(x => x.Id == member.Id));
        }
    }

    private async Task AssertGoneAsync(Person person)
    {
        await using var check = db.CreateContext();
        Assert.False(await check.Persons.AnyAsync(x => x.Id == person.Id));
    }

    private AppDbContext Runtime(params IInterceptor[] interceptors) =>
        PostgresFixture.CreateContext(db.RuntimeConnectionString, interceptors);

    private static ResetPasswordCommandHandler ResetPassword(AppDbContext context) => new(
        new ResetPasswordCommandValidator(),
        new EfRepository<PasswordResetToken, long>(context),
        new EfRepository<PasswordResetToken, long>(context),
        new AtomicWrites(context),
        new WriteTransactions(context),
        NullLogger<ResetPasswordCommandHandler>.Instance);

    private static VerifyEmailCommandHandler VerifyEmail(AppDbContext context) => new(
        new VerifyEmailCommandValidator(),
        new EfRepository<EmailVerificationToken, long>(context),
        new EfRepository<EmailVerificationToken, long>(context),
        new AtomicWrites(context),
        Confirmer(context),
        new WriteTransactions(context),
        NullLogger<VerifyEmailCommandHandler>.Instance);

    private static PendingRegistrationConfirmer Confirmer(AppDbContext context)
    {
        var pending = new EfRepository<PendingRegistration, long>(context);
        var persons = new EfRepository<Person, long>(context);

        return new PendingRegistrationConfirmer(pending, pending, persons,
            new EfRepository<GoogleUser, long>(context), persons, new AtomicWrites(context),
            new WriteTransactions(context), NullLogger<PendingRegistrationConfirmer>.Instance, TestCustomerLimits.For(context));
    }

    private static ConfirmTwoFactorAuthCommandHandler ConfirmTwoFactor(AppDbContext context) => new(
        new EfRepository<Person, long>(context),
        new EfRepository<TwoFactorAuth, long>(context),
        new EfRepository<TwoFactorAuth, long>(context),
        new EfRepository<TwoFactorEmailCode, long>(context),
        new AtomicWrites(context),
        new EfRepository<TwoFactorRecoveryCode, long>(context),
        new EfRepository<TwoFactorRecoveryCode, long>(context),
        new EveryAppCode(),
        new WriteTransactions(context));

    private static HardDeleteApplicationCommandHandler HardDeleteApplication(AppDbContext context) => new(
        new EfRepository<Application, long>(context),
        new EfRepository<Application, long>(context),
        new ScopeCascades(context),
        new WriteTransactions(context));

    private static HardDeletePersonCommandHandler HardDeletePerson(AppDbContext context) => new(
        new EfRepository<Person, long>(context),
        new EfRepository<Person, long>(context),
        new EfRepository<Application, long>(context),
        new EfRepository<Application, long>(context),
        new EfRepository<PasswordResetToken, long>(context),
        new EfRepository<PasswordResetToken, long>(context),
        new EfRepository<EmailVerificationToken, long>(context),
        new EfRepository<EmailVerificationToken, long>(context),
        new ErasedSubjects(context),
        new ScopeCascades(context),
        new WriteTransactions(context),
        new InvariantLocks(context),
        TestCustomerScopeCascade.For(context));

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

    private static Person NewMember(Scope scope, string email)
    {
        var (hash, salt) = Seeds.Credentials();

        return new Person
        {
            Name = "Invited Person",
            Email = email,
            PasswordHash = hash,
            Salt = salt,
            RoleId = (long)Roles.User,
            EmailVerified = true,
            ScopeMembership = new ScopeUser { ScopeId = scope.Id },
            ScopeId = scope.Id
        };
    }

    private async Task<string> SeedResetTokenAsync(Person person)
    {
        var token = SingleUseToken.New();

        await using var context = db.CreateContext();
        context.PasswordResetTokens.Add(new PasswordResetToken
        {
            PersonId = person.Id,
            TokenHash = SingleUseTokenHash.Of(token),
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        });
        await context.SaveChangesAsync();

        return token;
    }

    private async Task<string> SeedVerificationTokenAsync(Person person)
    {
        var token = SingleUseToken.New();

        await using var context = db.CreateContext();
        context.EmailVerificationTokens.Add(new EmailVerificationToken
        {
            PersonId = person.Id,
            TokenHash = SingleUseTokenHash.Of(token),
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        });
        await context.SaveChangesAsync();

        return token;
    }

    /// <summary>
    ///     A second factor enabled and not yet confirmed (UC-36): the authenticator app, or the email method with
    ///     one live code, <see cref="EmailCode" />.
    /// </summary>
    private async Task SeedPendingTwoFactorAsync(Person person, bool emailEnabled)
    {
        await using var context = db.CreateContext();
        var twoFactorAuth = new TwoFactorAuth
        {
            PersonId = person.Id,
            IsActive = false,
            AppEnabled = !emailEnabled,
            EmailEnabled = emailEnabled,
            TotpSecretEncrypted = emailEnabled ? null : [1, 2, 3, 4]
        };
        context.TwoFactorAuths.Add(twoFactorAuth);
        await context.SaveChangesAsync();

        if (emailEnabled)
        {
            context.TwoFactorEmailCodes.Add(new TwoFactorEmailCode
            {
                TwoFactorAuthId = twoFactorAuth.Id,
                CodeHash = Hash.EncodeWithRandomSalt(EmailCode, out var salt, PasswordHashing.Configuration),
                Salt = salt,
                ExpiresAt = DateTime.UtcNow.AddMinutes(10)
            });
            await context.SaveChangesAsync();
        }
    }

    private async Task<Application> SeedApplicationAsync(Scope scope, Person owner)
    {
        await using var context = db.CreateContext();
        var application = new Application
        {
            PublicId = Guid.NewGuid(),
            Name = $"app-{Guid.NewGuid():N}",
            ScopeId = scope.Id,
            OwnerId = owner.Id
        };
        context.Applications.Add(application);
        await context.SaveChangesAsync();
        return application;
    }

    private async Task SeedGoogleUserAsync(Scope scope)
    {
        await using var context = db.CreateContext();
        context.GoogleUsers.Add(new GoogleUser
        {
            PublicId = Guid.NewGuid(),
            GoogleId = Guid.NewGuid().ToString("N"),
            Name = "Google User",
            Email = Seeds.UniqueEmail("google"),
            ScopeId = scope.Id
        });
        await context.SaveChangesAsync();
    }

    private async Task<string> SeedPendingRegistrationAsync(Scope scope)
    {
        var tokenHash = SingleUseTokenHash.Of(SingleUseToken.New());
        var credentials = Seeds.Credentials();

        await using var context = db.CreateContext();
        context.PendingRegistrations.Add(new PendingRegistration
        {
            ScopeId = scope.Id,
            Name = "Pending Person",
            Email = Seeds.UniqueEmail("pending"),
            PasswordHash = credentials.Hash,
            Salt = credentials.Salt,
            TokenHash = tokenHash,
            ExpiresAt = DateTime.UtcNow.AddHours(1),
            CreatedAt = DateTime.UtcNow
        });
        await context.SaveChangesAsync();

        return tokenHash;
    }

    private async Task<ScopeOwnerInvitation> SeedOwnerInvitationAsync(Scope scope, Person invitee)
    {
        await using var context = db.CreateContext();
        var invitation = new ScopeOwnerInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scope.Id,
            InviteePersonId = invitee.Id,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(7)
        };
        context.ScopeOwnerInvitations.Add(invitation);
        await context.SaveChangesAsync();
        return invitation;
    }

    private async Task<long> SeedRegistrationInvitationAsync(
        Scope scope, string email, Application? sentByApplication = null, Person? sentBy = null)
    {
        await using var context = db.CreateContext();
        var invitation = new RegistrationInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scope.Id,
            Kind = RegistrationInvitationKinds.ScopeUser,
            Email = email,
            CodeHash = InvitationCode.New().Hash,
            CreatedAt = DateTime.UtcNow.AddMinutes(-10),
            ExpiresAt = DateTime.UtcNow.AddDays(7),
            InvitedByApplicationId = sentByApplication?.Id,
            InvitedByPersonId = sentBy?.Id
        };
        context.RegistrationInvitations.Add(invitation);
        await context.SaveChangesAsync();
        return invitation.Id;
    }

    /// <summary>An authenticator-app check that accepts any code: the tests are about locks, not codes.</summary>
    private sealed class EveryAppCode : ITotpCodeVerifier
    {
        public Task<bool> VerifyAsync(TwoFactorAuth twoFactorAuth, string? code) => Task.FromResult(true);
    }
}
