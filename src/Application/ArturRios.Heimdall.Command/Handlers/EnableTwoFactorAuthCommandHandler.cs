using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OtpNet;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="EnableTwoFactorAuthCommand" /> (UC-36, FR-2F-01…FR-2F-03): validates input
///     (AF-36c), confirms the caller is a live person eligible to opt in (AF-36b), refuses a caller
///     whose configuration is already active (AF-36a), refuses an Email selection the person's
///     account-email budget would refuse (AF-36f, AF-36g), verifies their current password (AF-36e,
///     FR-2F-18), then creates or overwrites (AF-36d) a pending
///     <see cref="TwoFactorAuth" /> row for the method(s) selected — generating and encrypting a TOTP
///     secret for the App method, and issuing a fresh 6-digit email code for the Email method.
/// </summary>
/// <remarks>
///     <para>
///         A Google User is never resolvable here: <see cref="GoogleUser" /> and <see cref="Person" />
///         are separate tables with separate <c>PublicId</c> spaces, and a Google-issued token's
///         subject names a <see cref="GoogleUser" />, not a <see cref="Person" /> (UC-25 step 8). The
///         person lookup below therefore already excludes every Google User — there is no live Google
///         session that could reach this handler with a person-shaped actor to begin with — and the
///         same lookup covers a bearer token naming a person who no longer exists, exactly as
///         <see cref="ResendVerificationEmailCommandHandler" />'s does. Both answer AF-36b's 403 alike,
///         so the endpoint never distinguishes "you're a Google User" from "you don't exist" from a
///         caller who could exploit the difference.
///     </para>
///     <para>
///         Nothing is activated here — <see cref="TwoFactorAuth.IsActive" /> stays <c>false</c> until
///         UC-37 confirms every selected method's code. AF-36d re-initiation is handled by finding the
///         caller's not-yet-active row (if any) and updating it in place rather than inserting a
///         second one, since §4.9 allows at most one row per person.
///     </para>
///     <para>
///         <b>The row never has no method</b> (System Requirements §4.9, #421). The selection is put on the
///         row, whole, before its first write: a first setup inserts the pending row with its methods, and
///         one that replaces a pending setup changes the row only from one selection to another, whichever
///         of its writes carries the change (the unit of work saves the row it read with the next thing
///         saved: a retired code, the new code inside the issuer's transaction, or the audit entry of a
///         request that was ended before it saved anything). The row used to be
///         inserted with neither method and given them by the last save, and a replacement cleared the
///         method dropped before it recorded the one selected, so a failure in between, or a confirmation
///         sent in between, found a row that asked no code of anybody, and UC-37 activated it. A first
///         setup that fails after its insert now leaves the pending row with the methods selected and, for
///         Email, possibly no code: UC-37 refuses it for the missing code (AF-37b, AF-37c), and the same
///         request sent again replaces it (AF-36d).
///     </para>
///     <para>
///         The password check is charged to the account's re-authentication budget
///         (<see cref="ReauthenticationBudget" />, FR-AU-13), and a missing or wrong password, or a
///         paused budget, is refused with the one message every re-authentication shares.
///     </para>
///     <para>
///         Selecting the Email method mails a code, so it is charged to the person's account-email
///         budget (<see cref="AccountEmailBudget" />, FR-2F-19), whatever else was selected with it.
///         The budget is read before the password, as AF-36a is, so a request that could not send costs
///         neither an Argon2id derivation nor a re-authentication charge (AF-36f, AF-36g); the send is
///         reserved — atomically, so a burst gets one — only once the password has checked out, so a
///         token without the password cannot spend the owner's day. App alone mails nothing and is
///         never held back by it.
///     </para>
///     <para>
///         <b>A reserved send that mailed nothing is given back</b> (AF-36h, FR-PE-16, #414, #420). Whatever
///         fails between the reservation and the hand-over of the new code to the sender — the pending
///         configuration's creation, the retirement of an earlier code, the code's insert, the commit, the
///         read of the scope's sender once the code is stored, an exception thrown there — leaves nothing
///         mailed, and the send used to stay charged: the retry was refused for the cooldown, and the person
///         held no code that worked meanwhile, at a first setup or once the one they held was retired. The
///         budget is now put back as the reservation found it, by one conditional write that applies only
///         while the budget still is as this request's reservation left it
///         (<see cref="AccountEmailBudget.TryReturnAsync" />), and the request answers the failure it had; the
///         retry replaces a code stored and never mailed. Once the code is handed to the sender the send
///         stands, whatever follows: a sender that fails, the configuration's last save. A return that fails,
///         or that finds the budget changed, changes nothing of the answer: it is logged, and the send stays
///         charged as it did before.
///     </para>
/// </remarks>
public class EnableTwoFactorAuthCommandHandler(
    IValidator<EnableTwoFactorAuthCommand> validator,
    IAsyncReadOnlyRepository<Person, long> personReader,
    IAsyncReadOnlyRepository<TwoFactorAuth, long> twoFactorReader,
    IAsyncRepository<TwoFactorAuth, long> twoFactorWriter,
    ITwoFactorEmailCodeIssuer emailCodeIssuer,
    ITotpSecretProtector totpSecretProtector,
    IAtomicWrites atomicWrites,
    AdminEmailOptions emailOptions,
    IRetryAfterAdvisor retryAfter,
    ILogger<EnableTwoFactorAuthCommandHandler> logger)
    : ICommandHandlerAsync<EnableTwoFactorAuthCommand, EnableTwoFactorAuthCommandOutput>
{
    private const string Issuer = "Heimdall";
    private const int TotpSecretLengthInBytes = 20; // 160 bits, the RFC 6238-recommended minimum.

    public async Task<DataOutput<EnableTwoFactorAuthCommandOutput?>> HandleAsync(
        EnableTwoFactorAuthCommand command, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<EnableTwoFactorAuthCommandOutput?>.New;

        // AF-36c: validate input shape.
        var validation = await validator.ValidateAsync(command, cancellationToken);

        if (!validation.IsValid)
        {
            return output.WithErrors(validation.Errors.Select(failure => failure.ErrorMessage));
        }

        // AF-36b: the caller must be a live person. See the remarks above for why this alone also
        // covers "the caller is a Google User".
        var person = await personReader.Query()
            .FirstOrDefaultAsync(x => x.PublicId == command.ActingPersonId && !x.IsDeleted, cancellationToken);

        if (person is null)
        {
            return output.WithError(TwoFactorMessages.NotEligible);
        }

        var wantsApp = command.Methods.Contains("App", StringComparer.OrdinalIgnoreCase);
        var wantsEmail = command.Methods.Contains("Email", StringComparer.OrdinalIgnoreCase);

        var existing = await twoFactorReader.Query()
            .FirstOrDefaultAsync(x => x.PersonId == person.Id, cancellationToken);

        // AF-36a: an already-active configuration is not touched.
        if (existing is { IsActive: true })
        {
            return output.WithError(TwoFactorMessages.AlreadyActive);
        }

        // AF-36f, AF-36g (FR-2F-19): Email would mail a code the budget would refuse. Read from the
        // row already loaded, so it costs nothing; the reservation below is what decides.
        if (wantsEmail && AccountEmailBudget.RefusalOf(
                AccountEmailBudget.Peek(person, emailOptions), person, emailOptions, retryAfter) is { } early)
        {
            return output.WithError(early);
        }

        // AF-36e (FR-2F-18): the current password, missing or wrong alike, through the gate every
        // password check goes through (TH-03). Adding a factor requires proof of identity, as removing
        // one does (UC-39): the factor chosen here is the one UC-38 will demand of the account holder,
        // and a bearer token is not proof that they are present. After AF-36a, so a repeat
        // request costs no Argon2id derivation — the same order UC-42 keeps.
        //
        // FR-AU-13: charged to the re-authentication budget first. A paused budget still has the
        // password compared, and refuses it whatever the result, with the answer a wrong one gets.
        var admitted = await ReauthenticationBudget.TryChargeAsync(atomicWrites, person);

        if (string.IsNullOrWhiteSpace(command.CurrentPassword) ||
            !await PasswordHashGate.Shared.TextMatchesAsync(command.CurrentPassword, person.PasswordHash, person.Salt) ||
            !admitted)
        {
            return output.WithError(AuthMessages.PasswordOrCodeIncorrect);
        }

        await ReauthenticationBudget.ClearAsync(atomicWrites, person);

        if (!wantsEmail)
        {
            return await InitiateAsync(
                output, person, existing, wantsApp, wantsEmail, static () => { }, cancellationToken);
        }

        // FR-2F-19: the password checked out, so the send is reserved now, by one conditional write —
        // of a burst that all passed the read above, exactly what the budget has left goes through.
        var replaced = AccountEmailBudgetState.Of(person);

        if (AccountEmailBudget.RefusalOf(
                await AccountEmailBudget.TryReserveAsync(atomicWrites, person, emailOptions),
                person, emailOptions, retryAfter) is { } refusal)
        {
            return output.WithError(refusal);
        }

        // AF-36h (FR-PE-16, #414, #420): until the new code is handed to the sender nothing can have been
        // mailed, so a failure up to there gives the send back, whether it is answered or thrown and whether
        // the code was stored or not. The request answers that failure either way.
        var reserved = AccountEmailBudgetState.Of(person);
        var handedOver = false;

        try
        {
            var result = await InitiateAsync(
                output, person, existing, wantsApp, wantsEmail, () => handedOver = true, cancellationToken);

            if (!result.Success && !handedOver)
            {
                await GiveBackAsync(person, reserved, replaced);
            }

            return result;
        }
        catch when (!handedOver)
        {
            await GiveBackAsync(person, reserved, replaced);

            throw;
        }
    }

    /// <summary>
    ///     UC-36 steps 2 to 5, once the request is admitted: the pending configuration, the secret and the
    ///     code of the methods selected. <paramref name="handingOver" /> is called just before the email code
    ///     is handed to the sender (<see cref="ITwoFactorEmailCodeIssuer" />).
    /// </summary>
    private async Task<DataOutput<EnableTwoFactorAuthCommandOutput?>> InitiateAsync(
        DataOutput<EnableTwoFactorAuthCommandOutput?> output, Person person, TwoFactorAuth? existing,
        bool wantsApp, bool wantsEmail, Action handingOver, CancellationToken cancellationToken)
    {
        // UC-36 step 2: a pending row, or the existing not-yet-confirmed one (AF-36d).
        var twoFactorAuth = existing ?? new TwoFactorAuth { PersonId = person.Id, IsActive = false };
        var responseData = new EnableTwoFactorAuthCommandOutput();

        // §4.9, #421: the selection is on the row, whole, before anything is written, so that every write
        // of it below — its insert, a save made with a code's, the last one — stores at least one method.
        //
        // UC-36 step 3 (FR-2F-02): a fresh secret every time App is (re)selected, never returned again
        // once encrypted. AF-36d: re-initiation overwrites the pending configuration with the new
        // selection — a method dropped from a prior pending selection is cleared, not left enabled
        // alongside the new one, so UC-37 only ever asks for codes on the methods just (re)selected.
        if (wantsApp)
        {
            var secretKey = KeyGeneration.GenerateRandomKey(TotpSecretLengthInBytes);
            var base32Secret = Base32Encoding.ToString(secretKey);

            twoFactorAuth.AppEnabled = true;
            twoFactorAuth.TotpSecretEncrypted = totpSecretProtector.Protect(base32Secret);

            responseData.OtpAuthUri = BuildOtpAuthUri(person.Email, base32Secret);
        }
        else
        {
            twoFactorAuth.AppEnabled = false;
            twoFactorAuth.TotpSecretEncrypted = null;
        }

        twoFactorAuth.EmailEnabled = wantsEmail;

        if (existing is null)
        {
            var creation = await twoFactorWriter.CreateAsync(twoFactorAuth, cancellationToken);

            if (!creation.Success)
            {
                return output.WithErrors(creation.Errors);
            }
        }

        if (!wantsEmail)
        {
            var retirement = await emailCodeIssuer.RetireOutstandingAsync(twoFactorAuth.Id);

            if (retirement is not null)
            {
                return output.WithErrors(retirement);
            }
        }

        // UC-36 step 4 (FR-2F-03): a fresh 6-digit code every time Email is (re)selected, through
        // the same issuer UC-11's AF-11g and UC-46 use — prior outstanding codes retired first, so
        // only the code just mailed can ever be confirmed.
        if (wantsEmail)
        {
            var reissue = await emailCodeIssuer.ReissueAsync(
                twoFactorAuth, person.Email, handingOver, cancellationToken);

            if (reissue is not null)
            {
                return output.WithErrors(reissue);
            }

            responseData.EmailCodeSent = true;
        }

        var update = await twoFactorWriter.UpdateAsync(twoFactorAuth, cancellationToken);

        if (!update.Success)
        {
            return output.WithErrors(update.Errors);
        }

        return output
            .WithData(responseData)
            .WithMessage(TwoFactorMessages.SetupInitiated);
    }

    /// <summary>
    ///     Gives back the send this request reserved and mailed nothing for (AF-36h). Never throws: the
    ///     request is already failing, and answers that failure whatever becomes of the return.
    /// </summary>
    private async Task GiveBackAsync(
        Person person, AccountEmailBudgetState reserved, AccountEmailBudgetState replaced)
    {
        try
        {
            if (!await AccountEmailBudget.TryReturnAsync(atomicWrites, person, reserved, replaced))
            {
                // Another of the person's requests reserved a send since, or the budget was cleared: that
                // is not this request's to give back, and its own slot stays spent.
                logger.LogWarning(
                    "The send reserved for a two-factor setup code was not given back: " +
                    "the account-email budget has changed since it was reserved");
            }
        }
        catch (Exception exception)
        {
            // Neither the address nor the person in the log (NFR-22).
            logger.LogError(
                exception,
                "The send reserved for a two-factor setup code could not be given back: its return failed");
        }
    }

    /// <summary>
    ///     Builds the <c>otpauth://</c> provisioning URI a caller's authenticator app scans (FR-2F-02).
    ///     Otp.NET generates the secret; the URI format itself is RFC-conventional and built here.
    /// </summary>
    /// <remarks>
    ///     The label and the issuer are percent-encoded, the address included. An email is not a
    ///     URI-safe string: <c>bob+heimdall@example.com</c> interpolated raw yields a label whose
    ///     <c>+</c> an authenticator decodes as a space, so the account is provisioned under a name
    ///     that is not the caller's — or, for an address carrying <c>?</c> or <c>#</c>, the URI is cut
    ///     short and the secret lost. The secret itself is base32 and needs no encoding, but goes
    ///     through the same call rather than relying on that.
    /// </remarks>
    private static string BuildOtpAuthUri(string email, string base32Secret)
    {
        var label = $"{Uri.EscapeDataString(Issuer)}:{Uri.EscapeDataString(email)}";

        return $"otpauth://totp/{label}" +
               $"?secret={Uri.EscapeDataString(base32Secret)}" +
               $"&issuer={Uri.EscapeDataString(Issuer)}";
    }
}
