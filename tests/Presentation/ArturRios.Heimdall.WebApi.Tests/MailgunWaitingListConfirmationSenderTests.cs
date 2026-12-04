using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.WebApi.Email;
using ArturRios.Messaging.Email;
using ArturRios.Output;
using ArturRios.Util.Test.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Heimdall.WebApi.Tests;

// Unit tests for MailgunWaitingListConfirmationSender (UC-70, FR-WL-01): both links built from
// HEIMDALL_WAITING_LIST_URL with the token, a fixed subject, and a delivery failure that never reaches the caller.
public class MailgunWaitingListConfirmationSenderTests
{
    private sealed class StubEmailService : IEmailService
    {
        public string? To { get; private set; }
        public string? Subject { get; private set; }
        public string? Body { get; private set; }
        public Exception? ExceptionToThrow { get; init; }

        public Task<ProcessOutput> SendEmailAsync(string to, string subject, string body)
        {
            To = to;
            Subject = subject;
            Body = body;

            if (ExceptionToThrow is not null)
            {
                throw ExceptionToThrow;
            }

            return Task.FromResult(new ProcessOutput());
        }
    }

    private const string Token = "AbCdEf0123456789";

    private static MailgunWaitingListConfirmationSender Sender(IEmailService emailService, string url) =>
        new(emailService, new EmailDeliveryOptions { WaitingListUrl = url },
            NullLogger<MailgunWaitingListConfirmationSender>.Instance);

    [UnitTheory]
    [InlineData("https://heimdall.example/waiting-list")]
    [InlineData("https://heimdall.example/waiting-list/")]
    public async Task GivenTheBase_WhenSent_ThenTheConfirmAndLeaveLinksCarryTheToken(string url)
    {
        // Given
        var emailService = new StubEmailService();

        // When
        await Sender(emailService, url).SendAsync(new WaitingListConfirmationEmail("ada@test.local", Token));

        // Then
        Assert.Equal("ada@test.local", emailService.To);
        Assert.Equal(WaitingListConfirmationText.Subject, emailService.Subject);
        Assert.Contains($"https://heimdall.example/waiting-list/confirm?token={Token}", emailService.Body);
        Assert.Contains($"https://heimdall.example/waiting-list/leave?token={Token}", emailService.Body);
    }

    [UnitFact]
    public async Task GivenAConfirmedAddress_WhenSent_ThenOnlyTheLeaveLinkIsOffered()
    {
        // Given — a confirmed member asked again: there is nothing to confirm, only a way to leave (FR-WL-03)
        var emailService = new StubEmailService();

        // When
        await Sender(emailService, "https://heimdall.example/waiting-list")
            .SendAsync(new WaitingListConfirmationEmail("ada@test.local", Token, Confirmed: true));

        // Then
        Assert.Equal(WaitingListConfirmationText.ConfirmedSubject, emailService.Subject);
        Assert.Contains($"https://heimdall.example/waiting-list/leave?token={Token}", emailService.Body);
        Assert.DoesNotContain("/confirm", emailService.Body);
    }

    [UnitFact]
    public async Task GivenTheEmailServiceThrows_WhenSent_ThenTheFailureDoesNotReachTheCaller()
    {
        // Given
        var emailService = new StubEmailService { ExceptionToThrow = new HttpRequestException("unreachable") };

        // When
        var exception = await Record.ExceptionAsync(() =>
            Sender(emailService, "https://heimdall.example/waiting-list")
                .SendAsync(new WaitingListConfirmationEmail("ada@test.local", Token)));

        // Then
        Assert.Null(exception);
    }
}
