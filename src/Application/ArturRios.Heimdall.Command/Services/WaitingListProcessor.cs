using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Persistence;

namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     The half of UC-70 that runs after the caller has been answered (FR-WL-02): adds a new address and mails it, or
///     for a listed one mailed at least <see cref="ResendAfter" /> ago, replaces its token and mails the new one
///     (FR-WL-03): to confirm and leave while unconfirmed, only to leave once confirmed, so that a member who lost the
///     first email can still leave. An address mailed within the hour gets nothing.
/// </summary>
public class WaitingListProcessor(IWaitingList waitingList, IWaitingListConfirmationSender sender)
{
    public static readonly TimeSpan ResendAfter = TimeSpan.FromHours(1);

    public async Task ProcessAsync(WaitingListRequest request)
    {
        var now = DateTime.UtcNow;
        var token = SingleUseToken.New();
        var tokenHash = SingleUseTokenHash.Of(token);

        var added = await waitingList.TryAddAsync(new WaitingListEntry
        {
            Email = request.Email,
            ConfirmationTokenHash = tokenHash,
            CreatedAt = now,
            LastEmailSentAt = now,
            PrivacyNoticeVersion = LegalBasisRecorder.CurrentPrivacyNoticeVersion
        });

        if (added || await waitingList.TryRenewUnconfirmedAsync(request.Email, tokenHash, now, ResendAfter))
        {
            await sender.SendAsync(new WaitingListConfirmationEmail(request.Email, token));
        }
        else if (await waitingList.TryRenewConfirmedAsync(request.Email, tokenHash, now, ResendAfter))
        {
            await sender.SendAsync(new WaitingListConfirmationEmail(request.Email, token, Confirmed: true));
        }
    }
}
