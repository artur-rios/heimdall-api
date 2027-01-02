using System.Security.Cryptography;
using ArturRios.Billing;
using ArturRios.Data.Relational.Core.Entities;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Input.Validation;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Data.Persistence;
using ArturRios.Heimdall.Domain.Email;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Retention;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Output;
using ArturRios.Util.Hashing;
using ArturRios.Util.Test.Attributes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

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

    /// <summary>The purge's defaults, with a batch no table of the shared database fills: one save a table.</summary>
    private static readonly DataRetentionOptions s_everyRowDue = new() { PurgeBatchSize = 10_000 };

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
    public async Task GivenAResetHoldingThePersonsLinks_WhenAnotherOfTheirLinksIsFollowed_ThenOnlyTheFirstResetsThePassword()
    {
        // Given a person with four reset links: two that are followed, and between them two that are not, the
        // later of those stored first; and the reset of the first held once it has written the password, with
        // the other links still to retire (#427)
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        var token = await SeedResetTokenAsync(member);
        await SeedLinksStoredLaterFirstAsync("password_reset_token", member);
        var another = await SeedResetTokenAsync(member);
        var hold = WrotePassword();
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the other link is followed
        var (reset, second, blocked) = await OverlapAsync(
            hold,
            () => ResetPassword(held).HandleAsync(new ResetPasswordCommand { Token = token, NewPassword = "N3w-Passw0rd!" }),
            other,
            () => ResetPassword(other).HandleAsync(new ResetPasswordCommand { Token = another, NewPassword = "An0ther-Passw0rd!" }));

        // Then the second waited at the first of the person's links, holding none of them, and found its own
        // retired by the reset that went through (AF-13b): no link is left to follow, and the password is the
        // first's
        Assert.True(blocked);
        Assert.True(reset.Success, string.Join(" | ", reset.Errors));
        Assert.Equal([AuthMessages.TokenAlreadyUsed], second.Errors);
        await using var check = db.CreateContext();
        Assert.False(await check.PasswordResetTokens.AnyAsync(x => x.PersonId == member.Id && !x.Used));
        var stored = await check.Persons.SingleAsync(x => x.Id == member.Id);
        Assert.True(Hash.TextMatches("N3w-Passw0rd!", stored.PasswordHash, stored.Salt, PasswordHashing.Configuration));
    }

    [FunctionalFact]
    public async Task GivenAVerificationRetiringThePersonsOtherLinks_WhenAnotherOfTheirLinksIsFollowed_ThenBothFinish()
    {
        // Given a person with four verification links: two that are followed, and between them two that are
        // not, the later of those stored first; and the verification of the first held once it has retired one
        // of the two
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope, EmailVerified = false });
        var token = await SeedVerificationTokenAsync(member);
        await SeedLinksStoredLaterFirstAsync("email_verification_token", member);
        var another = await SeedVerificationTokenAsync(member);
        var hold = RetiredLink("email_verification_token");
        var log = new RecordingLogger<VerifyEmailCommandHandler>();
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the other link is followed, and its verification goes on to retire the same two links
        var (verification, second, blocked) = await OverlapAsync(
            hold,
            () => VerifyEmail(held, log).HandleAsync(new VerifyEmailCommand { Token = token }),
            other,
            () => VerifyEmail(other, log).HandleAsync(new VerifyEmailCommand { Token = another }));

        // Then
        Assert.True(blocked);
        Assert.True(verification.Success, string.Join(" | ", verification.Errors));
        Assert.True(second.Success, string.Join(" | ", second.Errors));
        Assert.Empty(log.Entries);
        await using var check = db.CreateContext();
        Assert.False(await check.EmailVerificationTokens.AnyAsync(x => x.PersonId == member.Id && !x.Used));
    }

    [FunctionalFact]
    public async Task GivenAResetHoldingThePersonsLinks_WhenThePersonIsHardDeleted_ThenBothFinish()
    {
        // Given a member with three more reset links than the one followed, one issued before it and two after,
        // the later of those stored first; and a reset held once it has written the password, with the other
        // links still to retire (#427)
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        await SeedResetTokenAsync(member);
        var token = await SeedResetTokenAsync(member);
        await SeedLinksStoredLaterFirstAsync("password_reset_token", member);
        var hold = WrotePassword();
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the person is hard-deleted, which takes their links by id, the earlier one first
        var (reset, deletion, blocked) = await OverlapAsync(
            hold,
            () => ResetPassword(held).HandleAsync(new ResetPasswordCommand { Token = token, NewPassword = "N3w-Passw0rd!" }),
            other,
            () => HardDeletePerson(other).HandleAsync(
                new HardDeletePersonCommand { Id = member.PublicId, ActingPersonId = Guid.NewGuid() }));

        // Then the deletion waited at the first link, which the reset took with the rest before it wrote any,
        // holding none the reset had still to retire, and both went through
        Assert.True(blocked);
        Assert.True(reset.Success, string.Join(" | ", reset.Errors));
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        await AssertGoneAsync(member);
    }

    [FunctionalFact]
    public async Task GivenAPersonHardDeleteHoldingTheirLinks_WhenOneOfThemIsFollowed_ThenBothFinish()
    {
        // Given a member holding two reset links, and their hard delete held once it has removed them, before it
        // removes the person
        var person = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = await Seeds.ScopeAsync(db) });
        await SeedResetTokenAsync(person);
        var token = await SeedResetTokenAsync(person);
        var hold = new PauseAfter("DELETE FROM heimdall.password_reset_token");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the later link is followed, and its reset asks for the person's links, the earlier one first
        var (deletion, reset, blocked) = await OverlapAsync(
            hold,
            () => HardDeletePerson(held).HandleAsync(
                new HardDeletePersonCommand { Id = person.PublicId, ActingPersonId = Guid.NewGuid() }),
            other,
            () => ResetPassword(other).HandleAsync(new ResetPasswordCommand { Token = token, NewPassword = "N3w-Passw0rd!" }));

        // Then the reset waited at the links holding nothing, least of all the person's row, and the deletion
        // went through. The reset then found its link gone, and is answered as for one it can no longer spend
        Assert.True(blocked);
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        Assert.Equal([AuthMessages.TokenAlreadyUsed], reset.Errors);
        await AssertGoneAsync(person);
    }

    [FunctionalFact]
    public async Task GivenAResetHoldingThePersonsLinks_WhenAnotherLinkIsIssuedForThem_ThenNeitherWaitsAndNoLinkIsLeft()
    {
        // Given a member with a reset link, and a reset held once it has written the password, holding the
        // link and the person's row
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        var token = await SeedResetTokenAsync(member);
        var hold = WrotePassword();
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When another link is issued for the person (UC-12, UC-52): an insert, whose foreign key asks for no
        // more of the person's row than a reset leaves free
        var (reset, issue, blocked) = await OverlapAsync(
            hold,
            () => ResetPassword(held).HandleAsync(new ResetPasswordCommand { Token = token, NewPassword = "N3w-Passw0rd!" }),
            other,
            () => ResetLinkService(other).IssueAndSendAsync(member));

        // Then the issue did not wait, both went through, and the reset retired the new link with the rest: it
        // was stored before the password's transaction ended
        Assert.False(blocked);
        Assert.True(reset.Success, string.Join(" | ", reset.Errors));
        Assert.False(issue.Failed, string.Join(" | ", issue.Errors));
        await using var check = db.CreateContext();
        Assert.Equal(2, await check.PasswordResetTokens.CountAsync(x => x.PersonId == member.Id));
        Assert.False(await check.PasswordResetTokens.AnyAsync(x => x.PersonId == member.Id && !x.Used));
    }

    [FunctionalFact]
    public async Task GivenAResetHoldingThePersonsLinks_WhenThePurgeRuns_ThenNeitherWaits()
    {
        // Given a member with two live reset links and one a month past expiry, and a reset held once it has
        // written the password, holding the live ones
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        var token = await SeedResetTokenAsync(member);
        await SeedResetTokenAsync(member);
        long expired;

        await using (var seed = db.CreateContext())
        {
            var stale = new PasswordResetToken
            {
                PersonId = member.Id,
                TokenHash = SingleUseTokenHash.Of(SingleUseToken.New()),
                ExpiresAt = DateTime.UtcNow.AddDays(-30)
            };
            seed.PasswordResetTokens.Add(stale);
            await seed.SaveChangesAsync();
            expired = stale.Id;
        }

        var hold = WrotePassword();
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the purge (NFR-19) runs: it takes links past expiry, which a reset neither locks nor writes, and
        // waits for no row in any case
        var (reset, purge, blocked) = await OverlapAsync(
            hold,
            () => ResetPassword(held).HandleAsync(new ResetPasswordCommand { Token = token, NewPassword = "N3w-Passw0rd!" }),
            other,
            () => TokenRetentionPurgeTests.Handler(other, s_everyRowDue).HandleAsync(new PurgeExpiredTokensCommand()));

        // Then the purge did not wait and removed the expired link, and the reset went through and retired the
        // live ones
        Assert.False(blocked);
        Assert.True(purge.Success, string.Join(" | ", purge.Errors));
        Assert.True(reset.Success, string.Join(" | ", reset.Errors));
        await using var check = db.CreateContext();
        Assert.False(await check.PasswordResetTokens.AnyAsync(x => x.Id == expired));
        Assert.Equal(2, await check.PasswordResetTokens.CountAsync(x => x.PersonId == member.Id && x.Used));
    }

    [FunctionalFact]
    public async Task GivenAVerificationRetiringThePersonsOtherLinks_WhenThePersonIsHardDeleted_ThenBothFinish()
    {
        // Given a member with two more verification links than the one followed, the later of them stored first,
        // and a verification held once it has retired one of the two
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope, EmailVerified = false });
        var token = await SeedVerificationTokenAsync(member);
        await SeedLinksStoredLaterFirstAsync("email_verification_token", member);
        var hold = RetiredLink("email_verification_token");
        var log = new RecordingLogger<VerifyEmailCommandHandler>();
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the person is hard-deleted while the verification is about to retire the other link
        var (verification, deletion, blocked) = await OverlapAsync(
            hold,
            () => VerifyEmail(held, log).HandleAsync(new VerifyEmailCommand { Token = token }),
            other,
            () => HardDeletePerson(other).HandleAsync(
                new HardDeletePersonCommand { Id = member.PublicId, ActingPersonId = Guid.NewGuid() }));

        // Then
        Assert.True(blocked);
        Assert.True(verification.Success, string.Join(" | ", verification.Errors));
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        Assert.Empty(log.Entries);
        await AssertGoneAsync(member);
    }

    [FunctionalFact]
    public async Task GivenAResetHoldingTheMembersLinks_WhenTheirScopeIsHardDeleted_ThenBothFinish()
    {
        // Given a member with three more reset links than the one followed, one issued before it and two after,
        // the later of those stored first; and a reset held once it has written the password, with the other
        // links still to retire (#427)
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        await SeedResetTokenAsync(member);
        var token = await SeedResetTokenAsync(member);
        await SeedLinksStoredLaterFirstAsync("password_reset_token", member);
        var hold = WrotePassword();
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the scope is hard-deleted, which takes its members' links by id, the earlier one first
        var (reset, deletion, blocked) = await OverlapAsync(
            hold,
            () => ResetPassword(held).HandleAsync(new ResetPasswordCommand { Token = token, NewPassword = "N3w-Passw0rd!" }),
            other,
            () => HardDeleteScope(other).HandleAsync(new HardDeleteScopeCommand { Id = scope.PublicId }));

        // Then
        Assert.True(blocked);
        Assert.True(reset.Success, string.Join(" | ", reset.Errors));
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        await AssertGoneAsync(scope, member);
    }

    [FunctionalFact]
    public async Task GivenAVerificationRetiringTheMembersOtherLinks_WhenTheirScopeIsHardDeleted_ThenBothFinish()
    {
        // Given a member with two more verification links than the one followed, the later of them stored first,
        // and a verification held once it has retired one of the two
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope, EmailVerified = false });
        var token = await SeedVerificationTokenAsync(member);
        await SeedLinksStoredLaterFirstAsync("email_verification_token", member);
        var hold = RetiredLink("email_verification_token");
        var log = new RecordingLogger<VerifyEmailCommandHandler>();
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the scope is hard-deleted while the verification is about to retire the other link
        var (verification, deletion, blocked) = await OverlapAsync(
            hold,
            () => VerifyEmail(held, log).HandleAsync(new VerifyEmailCommand { Token = token }),
            other,
            () => HardDeleteScope(other).HandleAsync(new HardDeleteScopeCommand { Id = scope.PublicId }));

        // Then
        Assert.True(blocked);
        Assert.True(verification.Success, string.Join(" | ", verification.Errors));
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        Assert.Empty(log.Entries);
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
    public async Task GivenAReissueHoldingTheCodeItRetired_WhenThePersonIsHardDeleted_ThenBothFinish()
    {
        // Given a person holding an email code, and a reissue of it held once it has retired that code, in the
        // transaction it shares with the insert of the new one (#403)
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        await SeedPendingTwoFactorAsync(person, emailEnabled: true);
        var hold = new PauseAfter("UPDATE heimdall.two_factor_email_code");
        await using var held = Runtime(hold);
        await using var other = Runtime();
        var configuration = await held.TwoFactorAuths.SingleAsync(x => x.PersonId == person.Id);

        // When the person is hard-deleted while the reissue is about to insert the new code, whose foreign key
        // asks for the configuration the deletion removes
        var (reissue, deletion, blocked) = await OverlapAsync(
            hold,
            () => CodeIssuer(held).ReissueAsync(configuration, person.Email),
            other,
            () => HardDeletePerson(other).HandleAsync(
                new HardDeletePersonCommand { Id = person.PublicId, ActingPersonId = Guid.NewGuid() }));

        // Then
        Assert.True(blocked);
        Assert.True(reissue is null, string.Join(" | ", reissue ?? []));
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        await AssertGoneAsync(person);
    }

    [FunctionalFact]
    public async Task GivenAResendHoldingTheLinkItRetired_WhenThePersonIsHardDeleted_ThenBothFinish()
    {
        // Given a person holding a verification link, and the replacement of it (UC-15, UC-51) held once it has
        // retired that link, in the transaction it shares with the insert of the new one (#405)
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailVerified = false });
        await SeedVerificationTokenAsync(person);
        var hold = new PauseAfter("UPDATE heimdall.email_verification_token");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the person is hard-deleted while the replacement is about to insert the new link, whose foreign
        // key asks for the person's row, the last row the deletion takes
        var (link, deletion, blocked) = await OverlapAsync(
            hold,
            () => LinkService(held).ReissueAndSendAsync(person),
            other,
            () => HardDeletePerson(other).HandleAsync(
                new HardDeletePersonCommand { Id = person.PublicId, ActingPersonId = Guid.NewGuid() }));

        // Then the deletion waited at the link, holding nothing the replacement asked for next, and both went
        // through
        Assert.True(blocked);
        Assert.False(link.Failed, string.Join(" | ", link.Errors));
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        await AssertGoneAsync(person);
    }

    [FunctionalFact]
    public async Task GivenAResendHoldingTheLinkItRetired_WhenTheMembersScopeIsHardDeleted_ThenBothFinish()
    {
        // Given a member holding a verification link, and the replacement of it held once it has retired that
        // link (#405)
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope, EmailVerified = false });
        await SeedVerificationTokenAsync(member);
        var hold = new PauseAfter("UPDATE heimdall.email_verification_token");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the scope is hard-deleted while the replacement is about to insert the new link
        var (link, deletion, blocked) = await OverlapAsync(
            hold,
            () => LinkService(held).ReissueAndSendAsync(member),
            other,
            () => HardDeleteScope(other).HandleAsync(new HardDeleteScopeCommand { Id = scope.PublicId }));

        // Then
        Assert.True(blocked);
        Assert.False(link.Failed, string.Join(" | ", link.Errors));
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        await AssertGoneAsync(scope, member);
    }

    [FunctionalFact]
    public async Task GivenAPersonHardDeleteHoldingTheirLinks_WhenALinkOfTheirsIsSentAgain_ThenBothFinish()
    {
        // Given a person holding a verification link, and their hard delete held once it has removed that link,
        // before it removes the person
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailVerified = false });
        await SeedVerificationTokenAsync(person);
        var hold = new PauseAfter("DELETE FROM heimdall.email_verification_token");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the link is sent again (UC-15, UC-51), and its transaction asks for the link first (#405)
        var (deletion, link, blocked) = await OverlapAsync(
            hold,
            () => HardDeletePerson(held).HandleAsync(
                new HardDeletePersonCommand { Id = person.PublicId, ActingPersonId = Guid.NewGuid() }),
            other,
            () => LinkService(other).ReissueAndSendAsync(person));

        // Then the replacement waited at the link holding nothing, least of all the person's row, and the
        // deletion went through. The replacement then found the link gone and is answered so (409), its
        // transaction rolled back
        Assert.True(blocked);
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        Assert.Equal([RelationalErrors.ConcurrencyMessage], link.Errors);
        await AssertGoneAsync(person);
    }

    [FunctionalFact]
    public async Task GivenAResendThatHasReadThePersonsLinks_WhenTheirLinkIsSentAgain_ThenOnlyTheLastLinkIsLive()
    {
        // Given a person who holds no live verification link, as one whose links have all expired, and a
        // replacement (UC-15, UC-51) held once it has read the links it is to retire: none
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailVerified = false });
        var hold = new PauseAfter("SELECT", "heimdall.email_verification_token");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When their link is sent again at the same moment, by an administrator's request beside their own
        var (first, second, blocked) = await OverlapAsync(
            hold,
            () => LinkService(held).ReissueAndSendAsync(person),
            other,
            () => LinkService(other).ReissueAndSendAsync(person));

        // Then the second waited for the first, which holds no row yet, and retired the link the first stored:
        // of the two links mailed, the later is the one that works (#428)
        Assert.False(first.Failed, string.Join(" | ", first.Errors));
        Assert.False(second.Failed, string.Join(" | ", second.Errors));
        Assert.Equal([true, false], await LinksUsedAsync(person));
        Assert.True(blocked);
    }

    [FunctionalFact]
    public async Task GivenAResendHoldingTheLinkItRetired_WhenTheirLinkIsSentAgain_ThenOnlyTheLastLinkIsLive()
    {
        // Given a person holding a verification link, and a replacement of it held once it has retired that
        // link, before it stores the new one
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailVerified = false });
        await SeedVerificationTokenAsync(person);
        var hold = new PauseAfter("UPDATE heimdall.email_verification_token");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When their link is sent again at the same moment
        var (first, second, blocked) = await OverlapAsync(
            hold,
            () => LinkService(held).ReissueAndSendAsync(person),
            other,
            () => LinkService(other).ReissueAndSendAsync(person));

        // Then the second waited for the first and retired its link too: it read the person's links only once
        // the first had stored its own, where it used to read them before and retire the same one link (#428)
        Assert.True(blocked);
        Assert.False(first.Failed, string.Join(" | ", first.Errors));
        Assert.False(second.Failed, string.Join(" | ", second.Errors));
        Assert.Equal([true, true, false], await LinksUsedAsync(person));
    }

    [FunctionalFact]
    public async Task GivenAResendThatHasReadThePersonsLinks_WhenAnotherPersonsLinkIsSentAgain_ThenItDoesNotWait()
    {
        // Given a replacement of one person's links held inside its transaction, with the lock of their links
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailVerified = false });
        var another = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailVerified = false });
        var hold = new PauseAfter("SELECT", "heimdall.email_verification_token");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When another person's link is sent again
        var (first, second, blocked) = await OverlapAsync(
            hold,
            () => LinkService(held).ReissueAndSendAsync(person),
            other,
            () => LinkService(other).ReissueAndSendAsync(another));

        // Then it did not wait: the lock is of one person's links, not of every person's (#428)
        Assert.False(blocked);
        Assert.False(first.Failed, string.Join(" | ", first.Errors));
        Assert.False(second.Failed, string.Join(" | ", second.Errors));
        Assert.Equal([false], await LinksUsedAsync(person));
        Assert.Equal([false], await LinksUsedAsync(another));
    }

    [FunctionalFact]
    public async Task GivenAVerificationHoldingItsToken_WhenTheLinkIsSentAgain_ThenBothFinish()
    {
        // Given a member with a verification link, and a verification (UC-14) held once it has spent the link,
        // before it writes the person
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope, EmailVerified = false });
        var token = await SeedVerificationTokenAsync(member);
        var hold = new PauseAfter("UPDATE heimdall.email_verification_token");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the link is sent again, and its replacement asks for the link the verification holds (#428)
        var (verification, link, blocked) = await OverlapAsync(
            hold,
            () => VerifyEmail(held).HandleAsync(new VerifyEmailCommand { Token = token }),
            other,
            () => LinkService(other).ReissueAndSendAsync(member));

        // Then the replacement waited at the link, holding the lock of the person's links and no row, least of
        // all the person's, which the verification wrote next; and both went through
        Assert.True(blocked);
        Assert.True(verification.Success, string.Join(" | ", verification.Errors));
        Assert.False(link.Failed, string.Join(" | ", link.Errors));
        await using var check = db.CreateContext();
        Assert.True(await check.Persons.Where(x => x.Id == member.Id).Select(x => x.EmailVerified).SingleAsync());
    }

    [FunctionalFact]
    public async Task GivenAResendHoldingTheLinkItRetired_WhenThatLinkIsFollowed_ThenBothFinish()
    {
        // Given a member with a verification link, and the replacement of it held once it has retired that
        // link, holding the lock of the person's links too (#428)
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope, EmailVerified = false });
        var token = await SeedVerificationTokenAsync(member);
        var hold = new PauseAfter("UPDATE heimdall.email_verification_token");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the link is followed (UC-14) while the replacement is about to store the new one
        var (link, verification, blocked) = await OverlapAsync(
            hold,
            () => LinkService(held).ReissueAndSendAsync(member),
            other,
            () => VerifyEmail(other).HandleAsync(new VerifyEmailCommand { Token = token }));

        // Then the verification waited at the link, holding nothing, and found it retired (AF-14b): the address
        // is not verified, and the new link is the person's one live link
        Assert.True(blocked);
        Assert.False(link.Failed, string.Join(" | ", link.Errors));
        Assert.Equal([AuthMessages.TokenAlreadyUsed], verification.Errors);
        Assert.Equal([true, false], await LinksUsedAsync(member));
        await using var check = db.CreateContext();
        Assert.False(await check.Persons.Where(x => x.Id == member.Id).Select(x => x.EmailVerified).SingleAsync());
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
            () => new InvitationRedemption(
                new RegistrationInvitations(held), new WriteTransactions(held), new InvariantLocks(held)).RedeemAsync(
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

    // The opening of an account (UC-80) takes the System Admin set's lock, which a deletion of the person takes
    // after the locks of their scopes and holds while it writes their rows (#411). It is the opening's only wait,
    // and it holds nothing then; what it holds afterwards, the person's row by its new account's foreign key, is
    // asked for only by a deletion that holds the set. So neither waits for the other while the other waits for it.

    [FunctionalFact]
    public async Task GivenAnAccountOpeningHoldingItsNewAccount_WhenThePersonIsHardDeleted_ThenBothFinish()
    {
        // Given a Scope Admin who owns a scope with another, and the opening of an account for them held once it
        // has inserted the account: it holds the set, and the person's row by the account's foreign key
        var scope = await Seeds.ScopeAsync(db);
        await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [scope] });
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [scope] });
        var hold = new PauseAfter("INSERT INTO heimdall.customer_account");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the person is hard-deleted, which locks their scope's row and then asks for the set
        var (opening, deletion, blocked) = await OverlapAsync(
            hold,
            () => OpenAccount(held).HandleAsync(new OpenCustomerAccountCommand { PersonId = person.PublicId, Plan = "growth" }),
            other,
            () => HardDeletePerson(other).HandleAsync(
                new HardDeletePersonCommand { Id = person.PublicId, ActingPersonId = Guid.NewGuid() }));

        // Then the deletion waited at the set, holding a row the opening never asks for, and both went through:
        // the account is gone with its holder
        Assert.True(blocked);
        Assert.True(opening.Success, string.Join(" | ", opening.Errors));
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        await AssertGoneAsync(person);
        await using var check = db.CreateContext();
        Assert.False(await check.CustomerAccounts.AnyAsync(x => x.PublicId == opening.Data!.Id));
    }

    [FunctionalFact]
    public async Task GivenAPersonHardDeleteHoldingTheirLinks_WhenAnAccountIsOpenedForThem_ThenBothFinish()
    {
        // Given a Scope Admin who owns a scope with another and holds a verification link, and their hard delete
        // held once it has removed that link: it holds their scope's row, the set and the link, and has yet to
        // remove the person
        var scope = await Seeds.ScopeAsync(db);
        await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [scope] });
        var person = await Seeds.PersonAsync(
            db, Roles.ScopeAdmin, new PersonOptions { Owns = [scope], EmailVerified = false });
        await SeedVerificationTokenAsync(person);
        var hold = new PauseAfter("DELETE FROM heimdall.email_verification_token");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When an account is opened for them (UC-80)
        var (deletion, opening, blocked) = await OverlapAsync(
            hold,
            () => HardDeletePerson(held).HandleAsync(
                new HardDeletePersonCommand { Id = person.PublicId, ActingPersonId = Guid.NewGuid() }),
            other,
            () => OpenAccount(other).HandleAsync(new OpenCustomerAccountCommand { PersonId = person.PublicId }));

        // Then the opening waited at the set holding nothing, least of all the person's row, and the deletion
        // went through. The opening then found the person gone and is answered so (AF-80a)
        Assert.True(blocked);
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        Assert.Equal([PersonMessages.PersonNotFound], opening.Errors);
        await AssertGoneAsync(person);
    }

    [FunctionalFact]
    public async Task GivenAPersonsLogicalDeletionHoldingTheirRow_WhenAnAccountIsOpenedForThem_ThenBothFinish()
    {
        // Given a Scope Admin who owns a scope with another, and their logical deletion (UC-09) held once it has
        // marked their row: it holds their scope's row, the set and the person's row
        var scope = await Seeds.ScopeAsync(db);
        await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [scope] });
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [scope] });
        var hold = new PauseAfter("UPDATE heimdall.person");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When an account is opened for them (UC-80)
        var (deletion, opening, blocked) = await OverlapAsync(
            hold,
            () => DeletePerson(held).HandleAsync(new DeletePersonCommand
            {
                Id = person.PublicId,
                ActingRole = (int)Roles.SystemAdmin,
                ActingPersonId = Guid.NewGuid()
            }),
            other,
            () => OpenAccount(other).HandleAsync(new OpenCustomerAccountCommand { PersonId = person.PublicId }));

        // Then the opening waited at the set, the deletion went through, and the opening found the person deleted
        // (AF-80a): no account names them
        Assert.True(blocked);
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        Assert.Equal([PersonMessages.PersonNotFound], opening.Errors);
        await using var check = db.CreateContext();
        Assert.True(await check.Persons.IgnoreQueryFilters().Where(x => x.Id == person.Id).Select(x => x.IsDeleted).SingleAsync());
        Assert.False(await check.CustomerAccounts.AnyAsync(x => x.PersonId == person.Id));
    }

    // Several rows of one kind taken inside one command (#392): a save that deletes them by id, beside a statement
    // that takes them as the table stores them. No interceptor stops a command between two rows, so a session of
    // the test's own holds the middle one of three, stored the last one first: the save has taken the first and
    // waits there, the other request is started, and the row is then let go.

    [FunctionalFact]
    public async Task GivenARegenerationRemovingTheOldRecoveryCodes_WhenTwoFactorIsDisabled_ThenBothFinish()
    {
        // Given a person with an active second factor and three recovery codes, the last of them stored first and
        // the middle one held
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        var codes = await SeedRecoveryCodesStoredLastFirstAsync(member);
        await using var holder = await OtherWriter.HoldingAsync(db, "two_factor_recovery_code", codes.Middle);
        await using var held = Runtime();
        await using var other = Runtime();

        // When two-factor is disabled, whose delete of the configuration takes its codes as the table stores them
        // (UC-39), while the regeneration has removed the first of the old codes and waits for the next
        var (regeneration, disabling, blocked) = await OverlapAtHeldRowAsync(
            holder,
            held,
            () => RegenerateRecoveryCodes(held).HandleAsync(new RegenerateRecoveryCodesCommand
            {
                Code = "000000",
                ActingPersonId = member.PublicId,
                ActingRole = (int)Roles.User
            }),
            other,
            () => DisableTwoFactor(other).HandleAsync(new DisableTwoFactorAuthCommand
            {
                Password = Seeds.Password,
                Code = "000000",
                ActingPersonId = member.PublicId,
                ActingRole = (int)Roles.User
            }));

        // Then the disabling waited at the configuration, holding no code the regeneration had still to remove,
        // both went through, and nothing of the second factor is left
        Assert.True(blocked);
        Assert.True(regeneration.Success, string.Join(" | ", regeneration.Errors));
        Assert.True(disabling.Success, string.Join(" | ", disabling.Errors));
        await using var check = db.CreateContext();
        Assert.False(await check.TwoFactorAuths.AnyAsync(x => x.PersonId == member.Id));
        Assert.False(await check.TwoFactorRecoveryCodes.AnyAsync(x => x.TwoFactorAuthId == codes.ConfigurationId));
    }

    [FunctionalFact]
    public async Task GivenARegenerationRemovingTheOldRecoveryCodes_WhenThePersonIsHardDeleted_ThenBothFinish()
    {
        // Given a person with an active second factor and three recovery codes, the last of them stored first and
        // the middle one held
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        var codes = await SeedRecoveryCodesStoredLastFirstAsync(member);
        await using var holder = await OtherWriter.HoldingAsync(db, "two_factor_recovery_code", codes.Middle);
        await using var held = Runtime();
        await using var other = Runtime();

        // When the person is hard-deleted, whose delete of the configuration takes its codes as the table stores
        // them (UC-10), while the regeneration has removed the first of the old codes and waits for the next
        var (regeneration, deletion, blocked) = await OverlapAtHeldRowAsync(
            holder,
            held,
            () => RegenerateRecoveryCodes(held).HandleAsync(new RegenerateRecoveryCodesCommand
            {
                Code = "000000",
                ActingPersonId = member.PublicId,
                ActingRole = (int)Roles.User
            }),
            other,
            () => HardDeletePerson(other).HandleAsync(
                new HardDeletePersonCommand { Id = member.PublicId, ActingPersonId = Guid.NewGuid() }));

        // Then
        Assert.True(blocked);
        Assert.True(regeneration.Success, string.Join(" | ", regeneration.Errors));
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        await AssertGoneAsync(member);
    }

    [FunctionalFact]
    public async Task GivenARegenerationThatHasReadTheOldRecoveryCodes_WhenAnotherRegenerates_ThenOnlyTheLastSetIsLeft()
    {
        // Given a person with an active second factor and three recovery codes, and a regeneration held once it
        // has read the codes it replaces
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        var codes = await SeedRecoveryCodesStoredLastFirstAsync(member);
        var hold = new PauseAfter("SELECT", "heimdall.two_factor_recovery_code");
        await using var held = Runtime(hold);
        await using var other = Runtime();
        var command = new RegenerateRecoveryCodesCommand
        {
            Code = "000000",
            ActingPersonId = member.PublicId,
            ActingRole = (int)Roles.User
        };

        // When the person regenerates again at the same moment
        var (first, second, blocked) = await OverlapAsync(
            hold,
            () => RegenerateRecoveryCodes(held).HandleAsync(command),
            other,
            () => RegenerateRecoveryCodes(other).HandleAsync(command));

        // Then the second waited at the configuration, which the first read the codes under, and replaced the
        // first's set too: the ten codes left are the ten it answered with
        Assert.True(blocked);
        Assert.True(first.Success, string.Join(" | ", first.Errors));
        Assert.True(second.Success, string.Join(" | ", second.Errors));
        await using var check = db.CreateContext();
        var left = await check.TwoFactorRecoveryCodes
            .Where(x => x.TwoFactorAuthId == codes.ConfigurationId)
            .Select(x => x.CodeHash)
            .ToListAsync();
        Assert.Equal(
            second.Data!.RecoveryCodes.Select(code => Convert.ToHexString(RecoveryCodes.DigestOf(code)!)).Order(),
            left.Select(Convert.ToHexString).Order());
    }

    [FunctionalFact]
    public async Task GivenAConfirmationRemovingTheAddressesOtherRegistrations_WhenTheScopeIsHardDeleted_ThenBothFinish()
    {
        // Given four pending registrations of one address in a scope: the one confirmed, and three others, the
        // last of them stored first and the middle one held
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites });
        var email = Seeds.UniqueEmail("pending");
        var tokenHash = await SeedPendingRegistrationAsync(scope, email);
        var others = await SeedStoredLastFirstAsync(id => NewPendingRegistration(scope, email, DateTime.UtcNow.AddHours(1), id));
        await using var holder = await OtherWriter.HoldingAsync(db, "pending_registration", others.Middle);
        var log = new RecordingLogger<PendingRegistrationConfirmer>();
        await using var held = Runtime();
        await using var other = Runtime();

        // When the scope is hard-deleted, which deletes its pending registrations in one statement (UC-05), while
        // the confirmation, its person created, has removed the first of the others and waits for the next
        var (confirmation, deletion, blocked) = await OverlapAtHeldRowAsync(
            holder,
            held,
            () => Confirmer(held, log).ConfirmAsync(tokenHash, Seeds.Password, DateTime.UtcNow),
            other,
            () => HardDeleteScope(other).HandleAsync(new HardDeleteScopeCommand { Id = scope.PublicId }));

        // Then the deletion waited at the registration the confirmation held, holding none it had still to
        // remove, and both went through
        Assert.True(blocked);
        Assert.Equal(PendingRegistrationOutcome.Confirmed, confirmation.Outcome);
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        Assert.Empty(log.Entries);
        await AssertGoneAsync(scope);
    }

    // The purge (NFR-19) beside the statements that take the same rows as the table stores them (#392). It used to
    // delete its batch by id and wait at the held row, like the saves above, and with seven of these pairs
    // PostgreSQL ended one side. It now passes a held row by, so there is no wait on its side to time: the purge is
    // done, the held row left, before the other request starts (PurgeBesideHeldRowAsync).

    [FunctionalFact]
    public async Task GivenAPurgeRemovingAScopesExpiredRegistrations_WhenTheScopeIsHardDeleted_ThenBothFinish()
    {
        // Given a scope with three pending registrations a month past expiry, the last of them stored first and
        // the middle one held
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites });
        var expired = await SeedStoredLastFirstAsync(id =>
            NewPendingRegistration(scope, Seeds.UniqueEmail("pending"), DateTime.UtcNow.AddDays(-30), id));

        // When the purge (NFR-19) runs, and then the scope is hard-deleted
        await PurgeBesideHeldRowAsync(
            "pending_registration",
            expired.Middle,
            purged => purged.PendingRegistrationsPurged,
            other => HardDeleteScope(other).HandleAsync(new HardDeleteScopeCommand { Id = scope.PublicId }));

        // Then
        await AssertGoneAsync(scope);
    }

    [FunctionalFact]
    public async Task GivenAPurgeRemovingAPersonsExpiredResetTokens_WhenTheirScopeIsHardDeleted_ThenBothFinish()
    {
        // Given a member with three reset tokens a month past expiry, the last of them stored first and the
        // middle one held
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        var expired = await SeedStoredLastFirstAsync(id => new PasswordResetToken
        {
            Id = id,
            PersonId = member.Id,
            TokenHash = SingleUseTokenHash.Of(SingleUseToken.New()),
            ExpiresAt = DateTime.UtcNow.AddDays(-30)
        });

        // When the purge runs, and then the scope is hard-deleted with its member
        await PurgeBesideHeldRowAsync(
            "password_reset_token",
            expired.Middle,
            purged => purged.PasswordResetTokensPurged,
            other => HardDeleteScope(other).HandleAsync(new HardDeleteScopeCommand { Id = scope.PublicId }));

        // Then
        await AssertGoneAsync(scope, member);
    }

    [FunctionalFact]
    public async Task GivenAPurgeRemovingAScopesEndedInvitations_WhenTheScopeIsHardDeleted_ThenBothFinish()
    {
        // Given a scope with three registration invitations that expired fifty days ago, the last of them stored
        // first and the middle one held
        var scope = await Seeds.ScopeAsync(db);
        var ended = await SeedStoredLastFirstAsync(id => EndedInvitation(scope, id));

        // When the purge runs, and then the scope is hard-deleted (UC-05), which deletes its invitations in one
        // statement
        await PurgeBesideHeldRowAsync(
            "registration_invitation",
            ended.Middle,
            purged => purged.RegistrationInvitationsPurged,
            other => HardDeleteScope(other).HandleAsync(new HardDeleteScopeCommand { Id = scope.PublicId }));

        // Then
        await AssertGoneAsync(scope);
    }

    [FunctionalFact]
    public async Task GivenAPurgeRemovingEndedInvitationsAPersonSent_WhenThePersonIsHardDeleted_ThenBothFinish()
    {
        // Given a member who sent three invitations, long ended, the last of them stored first and the middle
        // one held; the scope keeps another owner
        var scope = await Seeds.ScopeAsync(db);
        await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [scope] });
        var sender = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        var ended = await SeedStoredLastFirstAsync(id => EndedInvitation(scope, id, sentBy: sender));

        // When the purge runs, and then the sender is hard-deleted (UC-10), which clears the sender of those
        // invitations in one statement
        await PurgeBesideHeldRowAsync(
            "registration_invitation",
            ended.Middle,
            purged => purged.RegistrationInvitationsPurged,
            other => HardDeletePerson(other).HandleAsync(
                new HardDeletePersonCommand { Id = sender.PublicId, ActingPersonId = Guid.NewGuid() }));

        // Then — the held invitation outlives both, without its sender
        await AssertGoneAsync(sender);
        await using var check = db.CreateContext();
        var left = await check.RegistrationInvitations.SingleAsync(x => x.Id == ended.Middle);
        Assert.Null(left.InvitedByPersonId);
    }

    [FunctionalFact]
    public async Task GivenAPurgeRemovingEndedInvitationsAnApplicationSent_WhenTheApplicationIsHardDeleted_ThenBothFinish()
    {
        // Given an application that sent three invitations, long ended, the last of them stored first and the
        // middle one held
        var scope = await Seeds.ScopeAsync(db);
        var owner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [scope] });
        var application = await SeedApplicationAsync(scope, owner);
        var ended = await SeedStoredLastFirstAsync(id => EndedInvitation(scope, id, sentByApplication: application));

        // When the purge runs, and then the application is hard-deleted (UC-20), which clears the sender of
        // those invitations in one statement
        await PurgeBesideHeldRowAsync(
            "registration_invitation",
            ended.Middle,
            purged => purged.RegistrationInvitationsPurged,
            other => HardDeleteApplication(other).HandleAsync(
                new HardDeleteApplicationCommand { ScopeId = scope.PublicId, Id = application.PublicId }));

        // Then — the held invitation outlives both, without its sender
        await using var check = db.CreateContext();
        Assert.False(await check.Applications.AnyAsync(x => x.Id == application.Id));
        var left = await check.RegistrationInvitations.SingleAsync(x => x.Id == ended.Middle);
        Assert.Null(left.InvitedByApplicationId);
    }

    [FunctionalFact]
    public async Task GivenAPurgeRemovingAScopesEndedOwnerInvitations_WhenTheScopeIsHardDeleted_ThenBothFinish()
    {
        // Given a scope with three owner invitations declined 195 days ago, the last of them stored first and
        // the middle one held
        var scope = await Seeds.ScopeAsync(db);
        var invitee = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        var ended = await SeedStoredLastFirstAsync(id => EndedOwnerInvitation(scope, invitee, id));

        // When the purge runs, and then the scope is hard-deleted (UC-05), which deletes its owner invitations
        // in one statement
        await PurgeBesideHeldRowAsync(
            "scope_owner_invitation",
            ended.Middle,
            purged => purged.ScopeOwnerInvitationsPurged,
            other => HardDeleteScope(other).HandleAsync(new HardDeleteScopeCommand { Id = scope.PublicId }));

        // Then
        await AssertGoneAsync(scope);
    }

    [FunctionalFact]
    public async Task GivenAPurgeRemovingAPersonsEndedOwnerInvitations_WhenThePersonIsHardDeleted_ThenBothFinish()
    {
        // Given a Scope Admin with three owner invitations declined 195 days ago, the last of them stored first
        // and the middle one held
        var scope = await Seeds.ScopeAsync(db);
        var invitee = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        var ended = await SeedStoredLastFirstAsync(id => EndedOwnerInvitation(scope, invitee, id));

        // When the purge runs, and then the invitee is hard-deleted (UC-10), which deletes the invitations sent
        // to them in one statement
        await PurgeBesideHeldRowAsync(
            "scope_owner_invitation",
            ended.Middle,
            purged => purged.ScopeOwnerInvitationsPurged,
            other => HardDeletePerson(other).HandleAsync(
                new HardDeletePersonCommand { Id = invitee.PublicId, ActingPersonId = Guid.NewGuid() }));

        // Then
        await AssertGoneAsync(invitee);
    }

    [FunctionalFact]
    public async Task GivenAPurgeRemovingAConfigurationsExpiredEmailCodes_WhenTwoFactorIsDisabled_ThenBothFinish()
    {
        // Given a member whose second factor has three email codes a month past expiry, the last of them stored
        // first and the middle one held
        var scope = await Seeds.ScopeAsync(db);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = scope });
        var configuration = await SeedRecoveryCodesStoredLastFirstAsync(member);
        var expired = await SeedStoredLastFirstAsync(id => new TwoFactorEmailCode
        {
            Id = id,
            TwoFactorAuthId = configuration.ConfigurationId,
            CodeHash = RandomNumberGenerator.GetBytes(32),
            Salt = RandomNumberGenerator.GetBytes(16),
            ExpiresAt = DateTime.UtcNow.AddDays(-30)
        });

        // When the purge runs, and then the member disables two-factor (UC-39), which deletes the configuration:
        // its foreign key removes the codes as the table stores them
        await PurgeBesideHeldRowAsync(
            "two_factor_email_code",
            expired.Middle,
            purged => purged.TwoFactorEmailCodesPurged,
            other => DisableTwoFactor(other).HandleAsync(new DisableTwoFactorAuthCommand
            {
                Password = Seeds.Password,
                Code = "000000",
                ActingPersonId = member.PublicId,
                ActingRole = (int)Roles.User
            }));

        // Then
        await using var check = db.CreateContext();
        Assert.False(await check.TwoFactorAuths.AnyAsync(x => x.Id == configuration.ConfigurationId));
        Assert.False(await check.TwoFactorEmailCodes.AnyAsync(x => x.TwoFactorAuthId == configuration.ConfigurationId));
    }

    [FunctionalFact]
    public async Task GivenAPurgeRemovingAnApplicationsSpentCredentials_WhenTheApplicationIsHardDeleted_ThenBothFinish()
    {
        // Given an application with three credentials revoked a month ago, the last of them stored first and the
        // middle one held
        var scope = await Seeds.ScopeAsync(db);
        var owner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [scope] });
        var application = await SeedApplicationAsync(scope, owner);
        var spent = await SeedStoredLastFirstAsync(id => new ApplicationCredential
        {
            Id = id,
            ApplicationId = application.Id,
            SecretHash = Guid.NewGuid().ToString("N"),
            CreatedAt = DateTime.UtcNow.AddDays(-60),
            RevokedAt = DateTime.UtcNow.AddDays(-30)
        });

        // When the purge runs, and then the application is hard-deleted (UC-20): its foreign key removes the
        // credentials as the table stores them
        await PurgeBesideHeldRowAsync(
            "application_credential",
            spent.Middle,
            purged => purged.ApplicationCredentialsPurged,
            other => HardDeleteApplication(other).HandleAsync(
                new HardDeleteApplicationCommand { ScopeId = scope.PublicId, Id = application.PublicId }));

        // Then
        await using var check = db.CreateContext();
        Assert.False(await check.Applications.AnyAsync(x => x.Id == application.Id));
        Assert.False(await check.ApplicationCredentials.AnyAsync(x => x.ApplicationId == application.Id));
    }

    // Two passes over the invitations in one transaction, keyed by a person, beside a scope's hard delete, which
    // takes the scope's in one statement as the table stores them. The person's pass holds the invitation of its
    // first statement while the scope's delete, stopped there, holds the one its second statement asks for. No
    // scope's lock is common to the two: the person owns none of the scope.

    [FunctionalFact]
    public async Task GivenAnAnonymisationVoidingAPersonsOwnerInvitation_WhenAScopeTheyInvitedToIsHardDeleted_ThenBothFinish()
    {
        // Given nothing else due; then a Scope Admin deleted long ago, and a scope with two owner invitations: one
        // they sent, long ended, stored first, and an open one naming them, stored second; and the anonymisation
        // pass (NFR-20) held once it has voided the one naming them
        await DrainAnonymisationAsync();
        var scope = await Seeds.ScopeAsync(db);
        var erased = await Seeds.PersonAsync(db, Roles.ScopeAdmin, DeletedLongAgo);
        var third = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        var (sent, received) = await SeedStoredInOrderAsync(
            () => OwnerInvitation(scope, invitee: third, sentBy: erased, ended: true),
            () => OwnerInvitation(scope, invitee: erased, sentBy: null, ended: false));
        var hold = new PauseAfter("UPDATE heimdall.scope_owner_invitation");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the scope is hard-deleted (UC-05) while the pass is about to clear their name from the one they sent
        var (anonymisation, deletion, blocked) = await OverlapAsync(
            hold,
            () => IdentityAnonymisationTests.Handler(held).HandleAsync(new AnonymiseExpiredDeletionsCommand()),
            other,
            () => HardDeleteScope(other).HandleAsync(new HardDeleteScopeCommand { Id = scope.PublicId }));

        // Then the deletion waited for the pass, holding no invitation the pass had still to write, and both went
        // through
        Assert.True(blocked);
        Assert.True(anonymisation.Success, string.Join(" | ", anonymisation.Errors));
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        Assert.Equal(1, anonymisation.Data!.ScopeOwnerInvitationsVoided);
        await AssertGoneAsync(scope);
        await using var check = db.CreateContext();
        Assert.NotNull((await check.Persons.IgnoreQueryFilters().SingleAsync(x => x.Id == erased.Id)).AnonymisedAt);
        Assert.False(await check.ScopeOwnerInvitations.AnyAsync(x => x.Id == sent || x.Id == received));
    }

    [FunctionalFact]
    public async Task GivenAPersonHardDeleteRemovingTheOwnerInvitationsNamingThem_WhenAScopeTheyInvitedToIsHardDeleted_ThenBothFinish()
    {
        // Given a Scope Admin who owns nothing, and a scope with two owner invitations, both long ended: one they
        // sent, stored first, and one naming them, stored second; and their hard delete (UC-10) held once it has
        // removed the one naming them
        var scope = await Seeds.ScopeAsync(db);
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        var third = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        await SeedStoredInOrderAsync(
            () => OwnerInvitation(scope, invitee: third, sentBy: person, ended: true),
            () => OwnerInvitation(scope, invitee: person, sentBy: null, ended: true));
        var hold = new PauseAfter("DELETE FROM heimdall.scope_owner_invitation");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the scope is hard-deleted (UC-05) while the person's delete is about to remove their row, whose
        // foreign key clears their name from the one they sent
        var (personDeletion, scopeDeletion, blocked) = await OverlapAsync(
            hold,
            () => HardDeletePerson(held).HandleAsync(
                new HardDeletePersonCommand { Id = person.PublicId, ActingPersonId = Guid.NewGuid() }),
            other,
            () => HardDeleteScope(other).HandleAsync(new HardDeleteScopeCommand { Id = scope.PublicId }));

        // Then the scope's deletion waited for the person's, holding no invitation it had still to write, and both
        // went through
        Assert.True(blocked);
        Assert.True(personDeletion.Success, string.Join(" | ", personDeletion.Errors));
        Assert.True(scopeDeletion.Success, string.Join(" | ", scopeDeletion.Errors));
        await AssertGoneAsync(scope);
        await AssertGoneAsync(person);
    }

    [FunctionalFact]
    public async Task GivenAPersonHardDeleteClearingTheInvitationsTheySent_WhenAScopeTheirApplicationInvitedToIsHardDeleted_ThenBothFinish()
    {
        // Given a Scope Admin who no longer owns a scope (UC-22) and still owns an application in it, and two
        // registration invitations to the scope: one the application sent, stored first, and one they sent
        // themselves, stored second; and their hard delete (UC-10) held once it has cleared their own name
        var scope = await Seeds.ScopeAsync(db);
        var person = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        var application = await SeedApplicationAsync(scope, person);
        await SeedStoredInOrderAsync(
            () => EndedInvitation(scope, id: 0, sentByApplication: application),
            () => EndedInvitation(scope, id: 0, sentBy: person));
        var hold = new PauseAfter("UPDATE heimdall.registration_invitation");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the scope is hard-deleted (UC-05) while the person's delete is about to clear their application's
        // name from the other
        var (personDeletion, scopeDeletion, blocked) = await OverlapAsync(
            hold,
            () => HardDeletePerson(held).HandleAsync(
                new HardDeletePersonCommand { Id = person.PublicId, ActingPersonId = Guid.NewGuid() }),
            other,
            () => HardDeleteScope(other).HandleAsync(new HardDeleteScopeCommand { Id = scope.PublicId }));

        // Then
        Assert.True(blocked);
        Assert.True(personDeletion.Success, string.Join(" | ", personDeletion.Errors));
        Assert.True(scopeDeletion.Success, string.Join(" | ", scopeDeletion.Errors));
        await AssertGoneAsync(scope);
        await AssertGoneAsync(person);
    }

    [FunctionalFact]
    public async Task GivenACustomersHardDeleteRemovingTheirScopesOwnerInvitations_WhenAnAnonymisationVoidsOneTheySent_ThenBothFinish()
    {
        // Given nothing else due; then a customer who alone owns a billed scope, and a Scope Admin deleted long
        // ago: an ended owner invitation to the customer's scope that the Scope Admin sent, and an open one to
        // another scope that the customer sent, naming the Scope Admin; and the customer's hard delete (UC-10),
        // which takes their scope with them, held once it has removed that scope's owner invitations
        await DrainAnonymisationAsync();
        var account = await CustomerSeeds.AccountAsync(db, planId: null, status: CustomerAccountStatuses.NoPlan);
        var customer = await CustomerSeeds.HolderAsync(db, account);
        var billed = await CustomerSeeds.BilledScopeAsync(db, account);
        var another = await Seeds.ScopeAsync(db);
        var erased = await Seeds.PersonAsync(db, Roles.ScopeAdmin, DeletedLongAgo);
        var third = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        long open;

        await using (var seed = db.CreateContext())
        {
            var naming = OwnerInvitation(another, invitee: erased, sentBy: customer, ended: false);
            seed.ScopeOwnerInvitations.AddRange(
                OwnerInvitation(billed, invitee: third, sentBy: erased, ended: true), naming);
            await seed.SaveChangesAsync();
            open = naming.Id;
        }

        var hold = new PauseAfter("DELETE FROM heimdall.scope_owner_invitation");
        await using var held = Runtime(hold);
        await using var other = Runtime();

        // When the anonymisation pass (NFR-20) voids the invitation naming the Scope Admin, and goes on to clear
        // their name from the one in the customer's scope, while the customer's delete is about to remove the
        // customer's row, whose foreign key clears their name from the one the pass voided
        var (deletion, anonymisation, blocked) = await OverlapAsync(
            hold,
            () => HardDeletePerson(held).HandleAsync(
                new HardDeletePersonCommand { Id = customer.PublicId, ActingPersonId = Guid.NewGuid() }),
            other,
            () => IdentityAnonymisationTests.Handler(other).HandleAsync(new AnonymiseExpiredDeletionsCommand()));

        // Then the pass waited for the deletion, holding no invitation the deletion had still to write, and both
        // went through: the customer and their scope are gone, and the invitation they sent is voided and no
        // longer names them
        Assert.True(blocked);
        Assert.True(deletion.Success, string.Join(" | ", deletion.Errors));
        Assert.True(anonymisation.Success, string.Join(" | ", anonymisation.Errors));
        await AssertGoneAsync(billed);
        await AssertGoneAsync(customer);
        await using var check = db.CreateContext();
        var voided = await check.ScopeOwnerInvitations.SingleAsync(x => x.Id == open);
        Assert.Equal(ScopeOwnerInvitationOutcomes.Voided, voided.Outcome);
        Assert.Null(voided.InvitedByPersonId);
    }

    // The invitations are locked before anything is written (IScopeCascades, "The invitations, first and all at
    // once"): what keeps the hard deletes and the anonymisation above from holding one invitation while they
    // wait for another. Each transaction is read from its own commands.

    [FunctionalFact]
    public async Task GivenAnApplicationThatSentInvitations_WhenHardDeletingIt_ThenTheyAreLockedBeforeTheyAreWritten()
    {
        // Given
        var scope = await Seeds.ScopeAsync(db);
        var owner = await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { Owns = [scope] });
        var application = await SeedApplicationAsync(scope, owner);
        var invitationId = await SeedRegistrationInvitationAsync(scope, Seeds.UniqueEmail("invited"), application);
        var log = new CommandLog();

        // When
        await using (var context = Runtime(log))
        {
            var output = await HardDeleteApplication(context).HandleAsync(
                new HardDeleteApplicationCommand { ScopeId = scope.PublicId, Id = application.PublicId });

            Assert.True(output.Success, string.Join(" | ", output.Errors));
        }

        // Then (UC-20): an application is sent no owner invitation, so none is locked
        AssertInOrder(log.Commands,
            "SELECT 1 FROM heimdall.registration_invitation",
            "UPDATE heimdall.registration_invitation",
            "DELETE FROM heimdall.application");
        Assert.Equal(0, log.CountStartingWith("SELECT 1 FROM heimdall.scope_owner_invitation"));
        await using var check = db.CreateContext();
        Assert.Null((await check.RegistrationInvitations.SingleAsync(x => x.Id == invitationId)).InvitedByApplicationId);
    }

    [FunctionalFact]
    public async Task GivenACustomerWhoAloneOwnsBilledScopes_WhenHardDeletingThem_ThenEveryInvitationIsLockedOnceBeforeAnythingIsWritten()
    {
        // Given a customer who alone owns two billed scopes, with a pending registration and both kinds of
        // invitation in each, and who sent an invitation to a third scope
        var account = await CustomerSeeds.AccountAsync(db, planId: null, status: CustomerAccountStatuses.NoPlan);
        var customer = await CustomerSeeds.HolderAsync(db, account);
        var open = new ScopeOptions { RegistrationMode = RegistrationModes.OpenWithoutInvites };
        Scope[] billed = [await CustomerSeeds.BilledScopeAsync(db, account, open), await CustomerSeeds.BilledScopeAsync(db, account, open)];
        var invitee = await Seeds.PersonAsync(db, Roles.ScopeAdmin);

        foreach (var scope in billed)
        {
            await SeedPendingRegistrationAsync(scope);
            await SeedRegistrationInvitationAsync(scope, Seeds.UniqueEmail("invited"), sentBy: customer);
            await SeedOwnerInvitationAsync(scope, invitee);
        }

        var elsewhere = await Seeds.ScopeAsync(db);
        var sentElsewhere = await SeedRegistrationInvitationAsync(elsewhere, Seeds.UniqueEmail("invited"), sentBy: customer);
        var log = new CommandLog();

        // When (UC-10): the two scopes go with the customer, one after the other, and then the customer
        await using (var context = Runtime(log))
        {
            var output = await HardDeletePerson(context).HandleAsync(
                new HardDeletePersonCommand { Id = customer.PublicId, ActingPersonId = Guid.NewGuid() });

            Assert.True(output.Success, string.Join(" | ", output.Errors));
        }

        // Then each table's invitations were locked by one statement, for both scopes and the customer, ahead of
        // the first row any of the three deletions writes
        AssertInOrder(log.Commands,
            "SELECT 1 FROM heimdall.registration_invitation",
            "SELECT 1 FROM heimdall.scope_owner_invitation",
            "DELETE FROM heimdall.pending_registration",
            "DELETE FROM heimdall.registration_invitation",
            "DELETE FROM heimdall.scope_owner_invitation",
            "DELETE FROM heimdall.scope",
            "DELETE FROM heimdall.person");
        Assert.Equal(1, log.CountStartingWith("SELECT 1 FROM heimdall.registration_invitation"));
        Assert.Equal(1, log.CountStartingWith("SELECT 1 FROM heimdall.scope_owner_invitation"));
        Assert.Equal(2, log.CountStartingWith("DELETE FROM heimdall.pending_registration"));
        await AssertGoneAsync(billed[0]);
        await AssertGoneAsync(billed[1]);
        await AssertGoneAsync(customer);
        await using var check = db.CreateContext();
        Assert.Null((await check.RegistrationInvitations.SingleAsync(x => x.Id == sentElsewhere)).InvitedByPersonId);
    }

    [FunctionalFact]
    public async Task GivenADeletedCustomerWhoAloneOwnsABilledScope_WhenAnonymisingThem_ThenTheScopesInvitationsAreLockedBeforeTheirRowIsWritten()
    {
        // Given nothing else due; then a customer deleted long ago who alone owns a billed scope with both kinds
        // of invitation
        await DrainAnonymisationAsync();
        var customer = await Seeds.PersonAsync(db, Roles.ScopeAdmin, DeletedLongAgo);
        var account = await CustomerSeeds.AccountAsync(
            db, planId: null, status: CustomerAccountStatuses.NoPlan, holder: customer);
        var scope = await CustomerSeeds.BilledScopeAsync(db, account);
        await SeedRegistrationInvitationAsync(scope, Seeds.UniqueEmail("invited"));
        await SeedOwnerInvitationAsync(scope, await Seeds.PersonAsync(db, Roles.ScopeAdmin));
        var log = new CommandLog();

        // When the anonymisation pass (NFR-20) anonymises them, and their scope goes with them
        await using (var context = Runtime(log))
        {
            var output = await IdentityAnonymisationTests.Handler(context).HandleAsync(new AnonymiseExpiredDeletionsCommand());

            Assert.True(output.Success, string.Join(" | ", output.Errors));
            Assert.Equal(1, output.Data!.PersonsAnonymised);
        }

        // Then, from the lock of their scope that starts their transaction: the invitations, then their own row,
        // then the scope's rows
        var commands = log.Commands.ToList();
        var locked = commands.FindIndex(command => StartsWithTable(command, "SELECT 1 FROM heimdall.registration_invitation"));
        Assert.True(locked >= 0, "No registration invitation was locked.");
        var began = commands.FindLastIndex(locked, command => StartsWithTable(command, "SELECT 1 FROM heimdall.scope"));
        Assert.True(began >= 0, "The invitations were locked before the scope's lock.");
        AssertInOrder(commands.Skip(began),
            "SELECT 1 FROM heimdall.scope",
            "SELECT 1 FROM heimdall.registration_invitation",
            "SELECT 1 FROM heimdall.scope_owner_invitation",
            "UPDATE heimdall.person",
            "DELETE FROM heimdall.registration_invitation",
            "DELETE FROM heimdall.scope_owner_invitation",
            "DELETE FROM heimdall.scope");
        await AssertGoneAsync(scope);
    }

    [FunctionalFact]
    public async Task GivenAnAccountWithTwoBilledScopes_WhenTheBillingPassPurgesThem_ThenEveryInvitationIsLockedOnceBeforeAnythingIsWritten()
    {
        // Given an account with two billed scopes, each with both kinds of invitation
        var account = await CustomerSeeds.AccountAsync(db, planId: null, status: CustomerAccountStatuses.NoPlan);
        Scope[] billed = [await CustomerSeeds.BilledScopeAsync(db, account), await CustomerSeeds.BilledScopeAsync(db, account)];
        var invitee = await Seeds.PersonAsync(db, Roles.ScopeAdmin);

        foreach (var scope in billed)
        {
            await SeedRegistrationInvitationAsync(scope, Seeds.UniqueEmail("invited"));
            await SeedOwnerInvitationAsync(scope, invitee);
        }

        var log = new CommandLog();

        // When the billing pass's deletion purges the account's scopes (FR-BI-23), in its transaction
        await using (var context = Runtime(log))
        {
            await using var transaction = await new WriteTransactions(context).BeginAsync();
            var purge = await TestCustomerScopeCascade.For(context).PurgeBilledScopesAsync(account.Id);

            Assert.Empty(purge.Errors);
            Assert.Equal(2, purge.Scopes);
            await transaction.CommitAsync();
        }

        // Then
        AssertInOrder(log.Commands,
            "SELECT 1 FROM heimdall.scope",
            "SELECT 1 FROM heimdall.registration_invitation",
            "SELECT 1 FROM heimdall.scope_owner_invitation",
            "DELETE FROM heimdall.pending_registration",
            "DELETE FROM heimdall.registration_invitation",
            "DELETE FROM heimdall.scope_owner_invitation",
            "DELETE FROM heimdall.scope");
        Assert.Equal(1, log.CountStartingWith("SELECT 1 FROM heimdall.registration_invitation"));
        Assert.Equal(1, log.CountStartingWith("SELECT 1 FROM heimdall.scope_owner_invitation"));
        await AssertGoneAsync(billed[0]);
        await AssertGoneAsync(billed[1]);
    }

    [FunctionalFact]
    public async Task GivenAnErasedPersonAndGoogleUser_WhenTheirInvitationsAreForgotten_ThenEachTablesAreLockedBeforeTheyAreWritten()
    {
        // Given nothing else due; then a Scope Admin and a Google User deleted long ago
        await DrainAnonymisationAsync();
        var scope = await Seeds.ScopeAsync(db);
        var erased = await Seeds.PersonAsync(db, Roles.ScopeAdmin, DeletedLongAgo);
        await SeedOwnerInvitationAsync(scope, erased);
        await SeedRegistrationInvitationAsync(scope, Seeds.UniqueEmail("invited"), sentBy: erased);
        await SeedGoogleUserAsync(scope, deletedLongAgo: true);
        var log = new CommandLog();

        // When the anonymisation pass (NFR-20) anonymises them and forgets them in the invitations
        await using (var context = Runtime(log))
        {
            var output = await IdentityAnonymisationTests.Handler(context).HandleAsync(new AnonymiseExpiredDeletionsCommand());

            Assert.True(output.Success, string.Join(" | ", output.Errors));
            Assert.Equal(2, output.Data!.TotalAnonymised);
            Assert.Equal(1, output.Data.ScopeOwnerInvitationsVoided);
        }

        // Then the person's owner invitations, then the registration invitations, each locked and then written;
        // and the Google User's registration invitations, locked and then deleted
        AssertInOrder(log.Commands,
            "SELECT 1 FROM heimdall.scope_owner_invitation",
            "UPDATE heimdall.scope_owner_invitation",
            "SELECT 1 FROM heimdall.registration_invitation",
            "UPDATE heimdall.registration_invitation",
            "DELETE FROM heimdall.registration_invitation");
        var commands = log.Commands.ToList();
        var lastLock = commands.FindLastIndex(command => StartsWithTable(command, "SELECT 1 FROM heimdall.registration_invitation"));
        var lastDelete = commands.FindLastIndex(command => StartsWithTable(command, "DELETE FROM heimdall.registration_invitation"));
        Assert.Equal(2, log.CountStartingWith("SELECT 1 FROM heimdall.registration_invitation"));
        Assert.Equal(2, log.CountStartingWith("DELETE FROM heimdall.registration_invitation"));
        Assert.True(lastLock < lastDelete);
        Assert.True(commands.FindIndex(command => StartsWithTable(command, "DELETE FROM heimdall.registration_invitation")) < lastLock);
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

        // Then both kinds of invitation are locked first, and each kind of row is written by a statement of its
        // own, in the order IScopeCascades states
        AssertInOrder(log.Commands,
            "SELECT 1 FROM heimdall.registration_invitation",
            "SELECT 1 FROM heimdall.scope_owner_invitation",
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
        AssertInOrder(log.Commands,
            "UPDATE heimdall.application",
            "UPDATE heimdall.google_user",
            "UPDATE heimdall.person");
    }

    /// <summary>The overlap every test here makes (<see cref="LockWaits.OverlapAsync" />).</summary>
    private Task<(TFirst First, TSecond Second, bool Blocked)> OverlapAsync<TFirst, TSecond>(
        PauseAfter hold, Func<Task<TFirst>> first, AppDbContext secondContext, Func<Task<TSecond>> second) =>
        LockWaits.OverlapAsync(db, hold, first, secondContext, second);

    /// <summary>The overlap inside one command (<see cref="LockWaits.OverlapAtHeldRowAsync" />, #392).</summary>
    private Task<(TFirst First, TSecond Second, bool Blocked)> OverlapAtHeldRowAsync<TFirst, TSecond>(
        OtherWriter holder, AppDbContext firstContext, Func<Task<TFirst>> first, AppDbContext secondContext,
        Func<Task<TSecond>> second) =>
        LockWaits.OverlapAtHeldRowAsync(db, holder, firstContext, first, secondContext, second);

    /// <summary>
    ///     The purge (NFR-19) beside another request that takes the same rows, one of which a third transaction
    ///     holds (#392). The rows are three, stored the last one first (<see cref="SeedStoredLastFirstAsync" />),
    ///     and the middle one is held. A purge that waited for it would hold the first while the other request,
    ///     which follows the table, held the last and waited for the first: once the row is let go, each waits
    ///     for the other. The purge passes the held row by instead, so it is done before the other starts. Both
    ///     must succeed; the purge must not have waited, must have removed the other two and must count the held
    ///     one as still due; and the other request must have reached the held row.
    /// </summary>
    private async Task PurgeBesideHeldRowAsync<T>(
        string table, long heldId, Func<PurgeExpiredTokensCommandOutput, int> purgedOfTheTable,
        Func<AppDbContext, Task<T>> other)
        where T : ProcessOutput
    {
        await using var holder = await OtherWriter.HoldingAsync(db, table, heldId);
        await using var purging = Runtime();
        await using var second = Runtime();

        var (purge, result, purgeWaited, otherWaited) = await LockWaits.OverlapBesideHeldRowAsync(
            db,
            holder,
            purging,
            () => TokenRetentionPurgeTests.Handler(purging, s_everyRowDue).HandleAsync(new PurgeExpiredTokensCommand()),
            second,
            () => other(second));

        Assert.True(purge.Success, string.Join(" | ", purge.Errors));
        Assert.True(result.Success, string.Join(" | ", result.Errors));
        Assert.False(purgeWaited, "The purge waited for a row another transaction held.");
        Assert.True(otherWaited, "The other request never reached the row held.");
        Assert.True(purgedOfTheTable(purge.Data!) >= 2);
        Assert.True(purge.Data!.Backlog >= 1);
    }

    /// <summary>
    ///     Asserts each statement — a verb and its table — starts some command of the log, each first one after
    ///     the one before it.
    /// </summary>
    private static void AssertInOrder(IEnumerable<string> log, params string[] statements)
    {
        var commands = log.ToList();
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

    /// <summary>Whether each verification link the person was ever issued is used, in the order they were stored.</summary>
    private async Task<List<bool>> LinksUsedAsync(Person person)
    {
        await using var check = db.CreateContext();

        return await check.EmailVerificationTokens
            .Where(x => x.PersonId == person.Id)
            .OrderBy(x => x.Id)
            .Select(x => x.Used)
            .ToListAsync();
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
        new AtomicWrites(context),
        new WriteTransactions(context));

    private static VerifyEmailCommandHandler VerifyEmail(
        AppDbContext context, ILogger<VerifyEmailCommandHandler>? logger = null) => new(
        new VerifyEmailCommandValidator(),
        new EfRepository<EmailVerificationToken, long>(context),
        new EfRepository<EmailVerificationToken, long>(context),
        new AtomicWrites(context),
        Confirmer(context),
        new WriteTransactions(context),
        logger ?? NullLogger<VerifyEmailCommandHandler>.Instance);

    private static PendingRegistrationConfirmer Confirmer(
        AppDbContext context, ILogger<PendingRegistrationConfirmer>? logger = null)
    {
        var pending = new EfRepository<PendingRegistration, long>(context);
        var persons = new EfRepository<Person, long>(context);

        return new PendingRegistrationConfirmer(pending, pending, persons,
            new EfRepository<GoogleUser, long>(context), persons, new AtomicWrites(context),
            new WriteTransactions(context), logger ?? NullLogger<PendingRegistrationConfirmer>.Instance,
            TestCustomerLimits.For(context), new EfRepository<Scope, long>(context), new InvariantLocks(context));
    }

    private static RegenerateRecoveryCodesCommandHandler RegenerateRecoveryCodes(AppDbContext context)
    {
        var recoveryCodes = new EfRepository<TwoFactorRecoveryCode, long>(context);

        return new RegenerateRecoveryCodesCommandHandler(
            new EfRepository<Person, long>(context),
            new EfRepository<TwoFactorAuth, long>(context),
            recoveryCodes,
            recoveryCodes,
            new AtomicWrites(context),
            FactorVerifier(context),
            new WriteTransactions(context));
    }

    private static DisableTwoFactorAuthCommandHandler DisableTwoFactor(AppDbContext context) => new(
        new EfRepository<Person, long>(context),
        new EfRepository<TwoFactorAuth, long>(context),
        new EfRepository<TwoFactorAuth, long>(context),
        FactorVerifier(context),
        new AtomicWrites(context));

    private static TwoFactorFactorVerifier FactorVerifier(AppDbContext context) => new(
        new EfRepository<TwoFactorEmailCode, long>(context),
        new AtomicWrites(context),
        new EfRepository<TwoFactorRecoveryCode, long>(context),
        new EveryAppCode());

    /// <summary>The issuer of the email code, mailing nothing: the lookup of a sender would read the person deleted.</summary>
    private static TwoFactorEmailCodeIssuer CodeIssuer(AppDbContext context) => new(
        new EfRepository<TwoFactorEmailCode, long>(context),
        new EfRepository<TwoFactorEmailCode, long>(context),
        new NoCodeSender(),
        new NoCodeSender(),
        new AtomicWrites(context),
        new WriteTransactions(context));

    private sealed class NoCodeSender : ITwoFactorEmailSender, IScopeEmailSenders
    {
        public Task SendAsync(string email, string code, EmailSender? sender) => Task.CompletedTask;

        public Task<EmailSender?> ForScopeAsync(long scopeId, CancellationToken cancellationToken = default) =>
            Task.FromResult<EmailSender?>(null);

        public Task<EmailSender?> ForPersonAsync(Person person, CancellationToken cancellationToken = default) =>
            Task.FromResult<EmailSender?>(null);

        public Task<EmailSender?> ForPersonIdAsync(long personId, CancellationToken cancellationToken = default) =>
            Task.FromResult<EmailSender?>(null);
    }

    /// <summary>
    ///     The service that replaces a person's verification links (UC-15, UC-51), mailing nothing: the test is
    ///     about what its transaction holds.
    /// </summary>
    private static EmailVerificationService LinkService(AppDbContext context) => new(
        new EfRepository<EmailVerificationToken, long>(context),
        new EfRepository<Scope, long>(context),
        new NoLinkSender(),
        new EmailVerificationOptions(),
        new WriteTransactions(context),
        new AtomicWrites(context));

    private sealed class NoLinkSender : IEmailVerificationSender, IPasswordResetSender
    {
        public Task SendAsync(string email, string token, string? linkBase, EmailSender? sender) => Task.CompletedTask;
    }

    /// <summary>The issue of a password reset link (UC-12, UC-52), which mails nothing.</summary>
    private static PasswordResetService ResetLinkService(AppDbContext context) => new(
        new EfRepository<PasswordResetToken, long>(context),
        new EfRepository<Scope, long>(context),
        new NoLinkSender(),
        new PasswordResetOptions());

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
        TestCustomerScopeCascade.For(context),
        TestServerErrors.OutsideARequest);

    private static DeletePersonCommandHandler DeletePerson(AppDbContext context)
    {
        var persons = new EfRepository<Person, long>(context);

        return new DeletePersonCommandHandler(persons, new ScopeOwnershipChecker(persons), new AtomicWrites(context),
            new WriteTransactions(context), new InvariantLocks(context), TestCustomerScopeCascade.For(context),
            TestServerErrors.OutsideARequest);
    }

    private static OpenCustomerAccountCommandHandler OpenAccount(AppDbContext context)
    {
        var accounts = new EfRepository<CustomerAccount, long>(context);

        return new OpenCustomerAccountCommandHandler(
            new OpenCustomerAccountCommandValidator(),
            new EfRepository<Person, long>(context),
            accounts,
            new CustomerAccountViews(accounts, TestCustomerLimits.For(context), new BillingOptions(), new NullBillingProvider()),
            new WriteTransactions(context),
            new InvariantLocks(context));
    }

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
    ///     Two more live links of the person in <paramref name="table" />, the one with the later id stored first:
    ///     how any two rows can lie in a table that reuses the room its purged rows left. A read with no
    ///     <c>ORDER BY</c> follows the table and a write by id follows the ids, so the two take such rows
    ///     opposite ways (#383).
    /// </summary>
    private async Task SeedLinksStoredLaterFirstAsync(string table, Person person)
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();

        // Where a row goes is the table's choice, so the arrangement is read back, and made again if a row
        // landed elsewhere.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var earlier = await NextIdAsync();
            var later = await NextIdAsync();
            await InsertAsync(later);
            await InsertAsync(earlier);

            await using var stored = new NpgsqlCommand(
                $"SELECT id FROM heimdall.{table} WHERE id IN (@earlier, @later) ORDER BY ctid LIMIT 1", connection);
            stored.Parameters.AddWithValue("earlier", earlier);
            stored.Parameters.AddWithValue("later", later);

            if ((long)(await stored.ExecuteScalarAsync())! == later)
            {
                return;
            }

            await using var removal = new NpgsqlCommand(
                $"DELETE FROM heimdall.{table} WHERE id IN (@earlier, @later)", connection);
            removal.Parameters.AddWithValue("earlier", earlier);
            removal.Parameters.AddWithValue("later", later);
            await removal.ExecuteNonQueryAsync();
        }

        throw new InvalidOperationException($"No two rows of {table} were stored the later one first.");

        async Task<long> NextIdAsync()
        {
            await using var next = new NpgsqlCommand(
                $"SELECT nextval(pg_get_serial_sequence('heimdall.{table}', 'id'))", connection);

            return (long)(await next.ExecuteScalarAsync())!;
        }

        async Task InsertAsync(long id)
        {
            await using var insert = new NpgsqlCommand(
                $"INSERT INTO heimdall.{table} (id, person_id, token_hash, expires_at, used) " +
                "VALUES (@id, @person, @hash, @expires, FALSE)", connection);
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("person", person.Id);
            insert.Parameters.AddWithValue("hash", SingleUseTokenHash.Of(SingleUseToken.New()));
            insert.Parameters.AddWithValue("expires", DateTime.UtcNow.AddHours(1));
            await insert.ExecuteNonQueryAsync();
        }
    }

    /// <summary>
    ///     Holds a verification once it has retired one of the person's other links in <paramref name="table" />:
    ///     the save of a link it read, which writes the whole row, not the conditional write that spends the link
    ///     presented.
    /// </summary>
    private static PauseAfter RetiredLink(string table) => new($"UPDATE heimdall.{table}", "SET expires_at");

    /// <summary>
    ///     Holds a reset once it has written the password (UC-13): it has spent the link presented and holds the
    ///     person's row, and the statement that retires their other links is the one it sends next (#427).
    /// </summary>
    private static PauseAfter WrotePassword() => new("UPDATE heimdall.person");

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

    private async Task SeedGoogleUserAsync(Scope scope, bool deletedLongAgo = false)
    {
        await using var context = db.CreateContext();
        context.GoogleUsers.Add(new GoogleUser
        {
            PublicId = Guid.NewGuid(),
            GoogleId = Guid.NewGuid().ToString("N"),
            Name = "Google User",
            Email = Seeds.UniqueEmail("google"),
            ScopeId = scope.Id,
            IsDeleted = deletedLongAgo,
            DeletedAt = deletedLongAgo ? DateTime.UtcNow.AddDays(-365) : null,
            DeletionKind = deletedLongAgo ? (int)DeletionKinds.Administrative : null
        });
        await context.SaveChangesAsync();
    }

    private async Task<string> SeedPendingRegistrationAsync(Scope scope, string? email = null)
    {
        var pending = NewPendingRegistration(scope, email ?? Seeds.UniqueEmail("pending"), DateTime.UtcNow.AddHours(1));

        await using var context = db.CreateContext();
        context.PendingRegistrations.Add(pending);
        await context.SaveChangesAsync();

        return pending.TokenHash;
    }

    private static PendingRegistration NewPendingRegistration(Scope scope, string email, DateTime expiresAt, long id = 0)
    {
        var credentials = Seeds.Credentials();

        return new PendingRegistration
        {
            Id = id,
            ScopeId = scope.Id,
            Name = "Pending Person",
            Email = email,
            PasswordHash = credentials.Hash,
            Salt = credentials.Salt,
            TokenHash = SingleUseTokenHash.Of(SingleUseToken.New()),
            ExpiresAt = expiresAt,
            CreatedAt = expiresAt.AddHours(-24)
        };
    }

    /// <summary>A registration invitation of the scope that expired fifty days ago: past the thirty the purge keeps it.</summary>
    private static RegistrationInvitation EndedInvitation(
        Scope scope, long id, Person? sentBy = null, Application? sentByApplication = null) => new()
        {
            Id = id,
            PublicId = Guid.NewGuid(),
            ScopeId = scope.Id,
            Kind = RegistrationInvitationKinds.ScopeUser,
            Email = Seeds.UniqueEmail("invited"),
            CodeHash = InvitationCode.New().Hash,
            CreatedAt = DateTime.UtcNow.AddDays(-60),
            ExpiresAt = DateTime.UtcNow.AddDays(-50),
            InvitedByPersonId = sentBy?.Id,
            InvitedByApplicationId = sentByApplication?.Id
        };

    /// <summary>A scope owner invitation declined 195 days ago: past the ninety the purge keeps it.</summary>
    private static ScopeOwnerInvitation EndedOwnerInvitation(Scope scope, Person invitee, long id) => new()
    {
        Id = id,
        PublicId = Guid.NewGuid(),
        ScopeId = scope.Id,
        InviteePersonId = invitee.Id,
        CreatedAt = DateTime.UtcNow.AddDays(-200),
        ExpiresAt = DateTime.UtcNow.AddDays(-190),
        EndedAt = DateTime.UtcNow.AddDays(-195),
        Outcome = ScopeOwnerInvitationOutcomes.Declined
    };

    /// <summary>
    ///     An active second factor of the person's, by authenticator app, and three recovery codes stored the last
    ///     one first (<see cref="SeedStoredLastFirstAsync" />).
    /// </summary>
    private async Task<(long ConfigurationId, long First, long Middle, long Last)> SeedRecoveryCodesStoredLastFirstAsync(
        Person person)
    {
        var configuration = new TwoFactorAuth
        {
            PersonId = person.Id,
            IsActive = true,
            AppEnabled = true,
            TotpSecretEncrypted = [1, 2, 3, 4]
        };

        await using (var context = db.CreateContext())
        {
            context.TwoFactorAuths.Add(configuration);
            await context.SaveChangesAsync();
        }

        var codes = await SeedStoredLastFirstAsync(id => new TwoFactorRecoveryCode
        {
            Id = id,
            TwoFactorAuthId = configuration.Id,
            CodeHash = RandomNumberGenerator.GetBytes(32)
        });

        return (configuration.Id, codes.First, codes.Middle, codes.Last);
    }

    /// <summary>
    ///     Three rows of one kind with ascending ids — first, middle, last — stored the last one first, then the
    ///     first, then the middle: how rows can lie in a table that reuses the room its deleted rows left. A save
    ///     that deletes them goes by id, and a set-based statement or a foreign key's cascade follows the table, so
    ///     the two take such rows opposite ways (#392). The middle one is for the test to hold
    ///     (<see cref="LockWaits.OverlapAtHeldRowAsync" />): the save then holds the first and has not reached the
    ///     last, which the other side takes first.
    /// </summary>
    private async Task<(long First, long Middle, long Last)> SeedStoredLastFirstAsync<T>(Func<long, T> row)
        where T : Entity<long>
    {
        await using var context = db.CreateContext();
        var table = context.Model.FindEntityType(typeof(T))!.GetSchemaQualifiedTableName();
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();

        // One session stores the rows. A context that opens its connection for each save is handed whichever the
        // pool has idle, and each session keeps its own page of the table to insert into: once the table has
        // room on several pages, rows saved one after another land on them in no order, attempt after attempt.
        await context.Database.OpenConnectionAsync();

        // Where a row goes is the table's choice, so the arrangement is read back, and made again if a row
        // landed elsewhere.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var first = await NextIdAsync();
            var middle = await NextIdAsync();
            var last = await NextIdAsync();
            long[] storage = [last, first, middle];

            foreach (var id in storage)
            {
                context.Add(row(id));
                await context.SaveChangesAsync();
            }

            await using var stored = new NpgsqlCommand(
                $"SELECT array_agg(id ORDER BY ctid) FROM {table} WHERE id = ANY(@ids)", connection);
            stored.Parameters.AddWithValue("ids", storage);

            if (((long[])(await stored.ExecuteScalarAsync())!).SequenceEqual(storage))
            {
                return (first, middle, last);
            }

            await using var removal = new NpgsqlCommand($"DELETE FROM {table} WHERE id = ANY(@ids)", connection);
            removal.Parameters.AddWithValue("ids", storage);
            await removal.ExecuteNonQueryAsync();
            context.ChangeTracker.Clear();
        }

        throw new InvalidOperationException($"No three rows of {table} were stored the last one first.");

        async Task<long> NextIdAsync()
        {
            await using var next = new NpgsqlCommand($"SELECT nextval(pg_get_serial_sequence('{table}', 'id'))", connection);

            return (long)(await next.ExecuteScalarAsync())!;
        }
    }

    /// <summary>
    ///     Two rows of one kind, stored in the order given, which is also the order of their ids: the first is the
    ///     one a statement that follows the table takes first. Where a row goes is the table's choice, so the
    ///     arrangement is read back, and made again if a row landed elsewhere.
    /// </summary>
    /// <returns>The ids of the two.</returns>
    private async Task<(long First, long Second)> SeedStoredInOrderAsync<T>(Func<T> first, Func<T> second)
        where T : Entity<long>
    {
        await using var context = db.CreateContext();
        var table = context.Model.FindEntityType(typeof(T))!.GetSchemaQualifiedTableName();
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();

        // One session stores the rows, as in SeedStoredLastFirstAsync.
        await context.Database.OpenConnectionAsync();

        for (var attempt = 0; attempt < 5; attempt++)
        {
            var rows = new[] { first(), second() };

            foreach (var row in rows)
            {
                context.Add(row);
                await context.SaveChangesAsync();
            }

            long[] storage = [rows[0].Id, rows[1].Id];

            await using var stored = new NpgsqlCommand(
                $"SELECT array_agg(id ORDER BY ctid) FROM {table} WHERE id = ANY(@ids)", connection);
            stored.Parameters.AddWithValue("ids", storage);

            if (((long[])(await stored.ExecuteScalarAsync())!).SequenceEqual(storage))
            {
                return (storage[0], storage[1]);
            }

            await using var removal = new NpgsqlCommand($"DELETE FROM {table} WHERE id = ANY(@ids)", connection);
            removal.Parameters.AddWithValue("ids", storage);
            await removal.ExecuteNonQueryAsync();
            context.ChangeTracker.Clear();
        }

        throw new InvalidOperationException($"No two rows of {table} were stored in the order given.");
    }

    /// <summary>
    ///     A scope owner invitation: open for a week more, or ended — declined — a day ago, which the purge keeps
    ///     for ninety.
    /// </summary>
    private static ScopeOwnerInvitation OwnerInvitation(Scope scope, Person invitee, Person? sentBy, bool ended) => new()
    {
        PublicId = Guid.NewGuid(),
        ScopeId = scope.Id,
        InviteePersonId = invitee.Id,
        InvitedByPersonId = sentBy?.Id,
        CreatedAt = DateTime.UtcNow.AddDays(-2),
        ExpiresAt = DateTime.UtcNow.AddDays(7),
        EndedAt = ended ? DateTime.UtcNow.AddDays(-1) : null,
        Outcome = ended ? ScopeOwnerInvitationOutcomes.Declined : null
    };

    /// <summary>A person logically deleted by an administrator a year ago: past every retention window (NFR-20).</summary>
    private static PersonOptions DeletedLongAgo => new()
    {
        IsDeleted = true,
        Configure = person =>
        {
            person.DeletedAt = DateTime.UtcNow.AddDays(-365);
            person.DeletionKind = (int)DeletionKinds.Administrative;
        }
    };

    /// <summary>
    ///     Runs the anonymisation pass until it finds nobody due, so the run a test then times meets only the
    ///     persons that test seeded: the database is shared, and the pass takes whoever is due.
    /// </summary>
    private async Task DrainAnonymisationAsync()
    {
        await using var drain = db.CreateContext();

        for (var run = 0; run < 20; run++)
        {
            var output = await IdentityAnonymisationTests.Handler(drain).HandleAsync(new AnonymiseExpiredDeletionsCommand());

            if (output.Data!.TotalAnonymised == 0 && output.Data.ScopeOwnerInvitationsVoided == 0)
            {
                return;
            }
        }

        throw new InvalidOperationException("The anonymisation pass still found identities due after twenty runs.");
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
