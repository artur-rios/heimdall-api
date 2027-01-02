using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ArturRios.Heimdall.Command.Handlers;

/// <summary>
///     Handles <see cref="ResendTwoFactorChallengeCodeCommand" /> (UC-46, FR-2F-16): reissues the
///     email code for a challenge that is still outstanding, so someone who never received the first
///     one can ask for another without starting sign-in over.
/// </summary>
/// <remarks>
///     <para>
///         <b>Every path answers the same.</b> A valid challenge, an unknown one, a forged one, an
///         expired one, one naming a person who no longer exists or has been suspended, one
///         naming a person with no email method, and one that has spent its reissues all return
///         <see cref="TwoFactorMessages.ChallengeCodeResent" /> and no data. This is the endpoint's
///         security design rather than an economy of writing: it is anonymous, and an answer that
///         varied would say whether an address is registered and has email two-factor enabled — the
///         question UC-11's AF-11a…AF-11e and UC-38's AF-38a collapse their own answers to refuse.
///         The difference is only the sign: those collapse to one <c>401</c> because the caller asked
///         to be let in; this collapses to one <c>200</c> because they asked for something to be
///         sent, and "it has been sent if there was anything to send" is the most that can be said.
///     </para>
///     <para>
///         <b>Whatever the work throws, too</b> (#412). A forged or expired challenge stops at its token; only
///         a genuine one reaches the reads, the charge, the lock and the commit behind it, and each of those
///         can throw: the database fails a statement, ends the request to break a deadlock, loses a commit,
///         or the password-hash gate is full. Left to the pipeline, those were answered <c>500</c> or
///         <c>503</c>, which only a genuine challenge could ever be, so the status said what the single
///         answer keeps to itself. Everything after the token's check therefore runs inside one catch
///         (<see cref="TryReissueAsync" />): what it throws is logged once, at Error, and the caller gets
///         the one answer. A reissue the gate sheds is logged at Warning instead, with a text of its own
///         (#419): it is load, not a fault. The person asks again or signs in again. During a database
///         outage this endpoint so answers <c>200</c> while sending nothing. That was accepted when this
///         was decided: the answer only ever said that a code was sent if there was anything to send.
///     </para>
///     <para>
///         <b>So the document lists no <c>503</c> for it</b> (#423). <see cref="ContainsItsFailuresAttribute" />
///         says so to the catalogue of error responses, which otherwise lists the <c>503</c> of every failure
///         the code reaches. The promise it carries is this handler's to keep: nothing outside the catch
///         reaches the database or derives a password hash.
///     </para>
///     <para>
///         <b>It never extends the challenge.</b> Extending the window would mean returning a new
///         challenge token, and one could only be returned for a challenge that was real — exactly
///         the oracle above. So a reissue puts a fresh code inside the existing window and never
///         lengthens it. That window's ceiling is NFR-17's, which since the two lifetimes were
///         reconciled is the same ten minutes FR-2F-03 gives the code — which is what makes a reissue
///         inside it worth having rather than a formality.
///     </para>
///     <para>
///         <b>Why the reissues are capped.</b> FR-2F-13 retires an email code after five wrong
///         guesses. Without a cap this endpoint would relax that into "five guesses times however
///         many reissues the rate limiter permits", making a security bound a property of deployment
///         configuration. <see cref="MaxReissuesPerChallenge" /> puts it back in the requirement: at
///         most twenty guesses at a six-digit code per authentication, after which a further code
///         costs a fresh password check — which is the price FR-2F-13 always charged.
///     </para>
///     <para>
///         The count lives on the <c>TWO_FACTOR_AUTH</c> row rather than in a token claim, because a
///         claim could only be incremented by issuing a new token and this endpoint must never return
///         one. <c>LoginCommandHandler</c> clears it whenever it issues a challenge, which is what
///         makes the budget per-challenge rather than per-account.
///     </para>
/// </remarks>
[ContainsItsFailures]
public class ResendTwoFactorChallengeCodeCommandHandler(
    IAsyncReadOnlyRepository<Person, long> personReader,
    IAsyncReadOnlyRepository<TwoFactorAuth, long> twoFactorReader,
    IAtomicWrites atomicWrites,
    ITwoFactorChallengeTokenValidator challengeTokenValidator,
    ITwoFactorEmailCodeIssuer emailCodeIssuer,
    ILogger<ResendTwoFactorChallengeCodeCommandHandler> logger)
    : ICommandHandlerAsync<ResendTwoFactorChallengeCodeCommand, ResendTwoFactorChallengeCodeCommandOutput>
{
    /// <summary>
    ///     Reissues one challenge may authorize (FR-2F-13). Three, so the guessing bound stays a
    ///     stated constant — five attempts per code across at most four codes — rather than whatever
    ///     the rate limiter happens to permit.
    /// </summary>
    public const int MaxReissuesPerChallenge = 3;

    public async Task<DataOutput<ResendTwoFactorChallengeCodeCommandOutput?>> HandleAsync(
        ResendTwoFactorChallengeCodeCommand command, CancellationToken cancellationToken = default)
    {
        // UC-46 step 2. AF-46a: signature, expiry, and the MFA-pending claim — exactly UC-38 step 2's
        // check, made by the same validator, so the two endpoints agree on what a challenge token is.
        // AF-46e falls out of the same call: a full login token carries no MFA-pending claim.
        //
        // Outside the catch below, on purpose: it reads no database, only the token and the configured
        // keys, and runs for a forged token exactly as for a genuine one. A failure of it says nothing
        // of any challenge, and hiding it would answer 200 from an endpoint that can check no token.
        var principal = await challengeTokenValidator.ValidateAsync(command.ChallengeToken);

        // UC-46 steps 3-6. Done before the answer is built, but the answer does not depend on it:
        // each alternative flow is the absence of work rather than a refusal of its own, the same
        // way UC-12's AF-12a is, and so is a failure of the work (#412).
        if (principal is not null)
        {
            await TryReissueAsync(principal, cancellationToken);
        }

        // UC-46 step 7: the same answer either way.
        return DataOutput<ResendTwoFactorChallengeCodeCommandOutput?>.New
            .WithData(new ResendTwoFactorChallengeCodeCommandOutput())
            .WithMessage(TwoFactorMessages.ChallengeCodeResent);
    }

    /// <summary>
    ///     Everything a validated challenge token leads to, inside the one catch that keeps what it throws
    ///     out of the answer (FR-2F-16, #412). Work added to this use case belongs in here, so that no
    ///     later path escapes it.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>What was done stands.</b> Nothing is undone here. A charge made before the failure stays
    ///         made (FR-2F-13), as for a reissue that could not be stored. Up to the commit of the new code
    ///         the code the person holds is still the live one (#403). A failure after it — the commit's
    ///         answer lost though the database applied it, or the read of the scope's sender — leaves the
    ///         old code retired and the new one unmailed: the person asks again, within the challenge's
    ///         reissues, or signs in again.
    ///     </para>
    ///     <para>
    ///         <b>The log.</b> One line at Error, with a fixed text: no address, no code, no challenge
    ///         (NFR-22). The exception goes beside it, as the exception middleware logged the same
    ///         exception when it was left to answer the request; without it the line would say that a
    ///         reissue failed and not why.
    ///     </para>
    ///     <para>
    ///         <b>A shed is not a failure</b> (#419). When the password-hash gate is full it refuses the
    ///         derivation of the new code (TH-03): the protection working, which clears on its own. Left to
    ///         the pipeline it is answered <c>503</c> and kept out of the error log
    ///         (<c>PasswordHashSaturationFilter</c>). Here the answer stays the one answer, since only a
    ///         genuine challenge reaches the hashing, and the line is a Warning with a text of its own and
    ///         no exception: a gate that sheds under load would otherwise fill the log with stack traces.
    ///         The audit entry is that of any resend, so <c>CREDENTIAL_VERIFICATION_SHEDDING</c>, which
    ///         counts the entries that carry the gate's refusal, does not count it: the Warning is its
    ///         trace.
    ///     </para>
    ///     <para>
    ///         <b>A request that was aborted</b> is the one exception: the cancellation of the token this
    ///         was handled under goes on to the pipeline, which drops it quietly. Nobody reads an answer
    ///         to it, so there is none to keep uniform, and nothing failed, so it is not an Error. Any
    ///         other cancellation — a timeout inside the work while the caller still waits — is a failure
    ///         like the rest.
    ///     </para>
    /// </remarks>
    private async Task TryReissueAsync(TwoFactorChallengePrincipal principal, CancellationToken cancellationToken)
    {
        try
        {
            if (await ResolveReissuableAsync(principal) is { } target)
            {
                await ReissueAsync(target.Configuration, target.ChallengeId, target.Email, cancellationToken);
            }
        }
        catch (PasswordHashGateSaturatedException)
        {
            logger.LogWarning("A two-factor email code was not sent again: the password-hash gate shed its reissue");
        }
        catch (Exception exception) when (exception is not OperationCanceledException ||
                                          !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "A two-factor email code was not sent again: its reissue failed");
        }
    }

    /// <summary>
    ///     Charges one reissue against the challenge, then sends. The budget is spent before the
    ///     code goes out, and a failure to spend it stops the send: overcharging costs a person one
    ///     more wait, while undercharging would let the bound be stepped around by whatever made the
    ///     write fail. Neither outcome reaches the caller.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The charge is one conditional write (<see cref="IAtomicWrites" />) that only succeeds while
    ///         the challenge is still outstanding and under the cap. Incrementing a count read earlier
    ///         let parallel resends all read "under the cap" and overwrite each other's increments, so a
    ///         burst could mail many more codes — and buy many more guesses — than FR-2F-13 allows.
    ///     </para>
    ///     <para>
    ///         A reissue that could not be stored mails nothing and leaves the code the person holds as the
    ///         live one (<see cref="ITwoFactorEmailCodeIssuer.ReissueAsync" />); the charge stands, as above.
    ///         The answer cannot say so (FR-2F-16): a failure is only ever met by a challenge that was
    ///         genuine and had reissues left, which is what the single answer keeps to itself. So it is
    ///         logged here (#403), as the recovery worker logs a link it could not store (#394), since
    ///         nothing else would show it. A failure that is thrown, not returned, is logged by
    ///         <see cref="TryReissueAsync" /> (#412).
    ///     </para>
    /// </remarks>
    private async Task ReissueAsync(TwoFactorAuth twoFactorAuth, Guid challengeId, string email,
        CancellationToken cancellationToken)
    {
        if (!await atomicWrites.TryChargeEmailCodeReissueAsync(twoFactorAuth, challengeId, MaxReissuesPerChallenge))
        {
            return;
        }

        var errors = await emailCodeIssuer.ReissueAsync(twoFactorAuth, email, cancellationToken);

        if (errors is not null)
        {
            // Neither the address, the code nor the challenge in the log (NFR-22): the errors are the
            // repository's fixed texts.
            logger.LogError(
                "A two-factor email code was not sent again: its reissue could not be stored: {Errors}",
                string.Join(" | ", errors));
        }
    }

    /// <summary>
    ///     The configuration a reissue should be sent for and the address to send it to, or
    ///     <see langword="null" /> when there is nothing to send: the challenge is no longer the
    ///     person's outstanding one (AF-46a), it names nobody eligible (AF-46b), that person has no
    ///     active configuration or no email method (AF-46c), or its reissues are spent (AF-46d). The
    ///     caller cannot tell these apart from each other or from a token that did not validate
    ///     (AF-46a/AF-46e, <see cref="HandleAsync" />), and neither can this method's result.
    /// </summary>
    private async Task<(TwoFactorAuth Configuration, Guid ChallengeId, string Email)?> ResolveReissuableAsync(
        TwoFactorChallengePrincipal principal)
    {
        var person = await personReader.Query()
            // AF-46b. A restricted person is the exception to both halves (NFR-24): UC-11 lets them
            // sign in for their own rights, suspended or not, and a code they asked for is sent at
            // their request — the consent Art. 18(2) asks for — so the login it belongs to can finish.
            .FirstOrDefaultAsync(person => person.PublicId == principal.PersonId &&
                                           person.AnonymisedAt == null &&
                                           (!person.IsDeleted || person.ProcessingRestrictedAt != null));

        // FR-AU-11: a challenge issued before the person's last credential change is as dead here as
        // at UC-38, which would refuse it — so a code sent for it could never be used. It is AF-46a's
        // absence of work, like any other challenge that does not validate.
        if (person is null || principal.SecurityStamp != person.SecurityStamp)
        {
            return null;
        }

        var twoFactorAuth = await twoFactorReader.Query()
            .FirstOrDefaultAsync(configuration =>
                configuration.PersonId == person.Id && configuration.IsActive);

        // AF-46c — no active configuration, or one without the email method: an authenticator-app
        // holder has no code to resend. AF-46d — the challenge has spent its reissues.
        // FR-2F-10/FR-2F-16: only the outstanding challenge has a code to resend — not one already
        // redeemed, and not one a newer login has replaced.
        return twoFactorAuth is { EmailEnabled: true } &&
               twoFactorAuth.ChallengeId == principal.ChallengeId &&
               twoFactorAuth.EmailCodeReissueCount < MaxReissuesPerChallenge
            // The address is the person's stored one, read here rather than taken from the request:
            // the command carries no address field, and this is why.
            ? (twoFactorAuth, principal.ChallengeId, person.Email)
            : null;
    }
}
