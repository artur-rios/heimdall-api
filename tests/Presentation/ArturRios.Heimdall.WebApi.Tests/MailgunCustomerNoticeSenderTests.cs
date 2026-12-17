using ArturRios.Billing;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.WebApi.Email;
using ArturRios.Messaging.Email;
using ArturRios.Output;
using ArturRios.Util.Test.Attributes;
using Microsoft.Extensions.Logging;

namespace ArturRios.Heimdall.WebApi.Tests;

// Unit tests for MailgunCustomerNoticeSender (stage 2c): the composed notice goes to Hermes, and a refusal or a
// throw is reported as false and logged without the address, as MailgunRestrictionLiftNotifier does.
public class MailgunCustomerNoticeSenderTests
{
    private const string Recipient = "ada@test.local";

    private static readonly CustomerNoticeContent s_content = new(
        CustomerNoticeKinds.GraceStarted, "Ada", LapseCauses.PaymentFailed, new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc),
        SentAt: new DateTime(2026, 12, 8, 0, 0, 0, DateTimeKind.Utc));

    private sealed class StubEmailService : IEmailService
    {
        public string? To { get; private set; }
        public string? Subject { get; private set; }
        public string? Body { get; private set; }
        public string? ErrorToReport { get; init; }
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

            var output = new ProcessOutput();

            if (ErrorToReport is not null)
            {
                output.AddError(ErrorToReport);
            }

            return Task.FromResult(output);
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Text)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception) + exception));
    }

    private static MailgunCustomerNoticeSender Sender(IEmailService service, RecordingLogger<MailgunCustomerNoticeSender> logger) =>
        new(service, new BillingOptions(), logger);

    [UnitFact]
    public async Task GivenHermesAccepts_WhenSending_ThenTrueAndTheComposedNoticeGoesToTheAddress()
    {
        var service = new StubEmailService();

        var accepted = await Sender(service, new RecordingLogger<MailgunCustomerNoticeSender>())
            .SendAsync(Recipient, s_content);

        var (subject, body) = CustomerNoticeText.Compose(s_content, new BillingOptions());
        Assert.True(accepted);
        Assert.Equal(Recipient, service.To);
        Assert.Equal(subject, service.Subject);
        Assert.Equal(body, service.Body);
    }

    [UnitFact]
    public async Task GivenHermesRefuses_WhenSending_ThenFalseAndTheAddressIsNotLogged()
    {
        var logger = new RecordingLogger<MailgunCustomerNoticeSender>();

        var accepted = await Sender(new StubEmailService { ErrorToReport = "401" }, logger).SendAsync(Recipient, s_content);

        Assert.False(accepted);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Error);
        Assert.All(logger.Entries, entry => Assert.DoesNotContain(Recipient, entry.Text));
    }

    [UnitFact]
    public async Task GivenHermesThrows_WhenSending_ThenFalseAndTheAddressIsNotLogged()
    {
        var logger = new RecordingLogger<MailgunCustomerNoticeSender>();
        var service = new StubEmailService { ExceptionToThrow = new HttpRequestException("down") };

        var accepted = await Sender(service, logger).SendAsync(Recipient, s_content);

        Assert.False(accepted);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Error);
        Assert.All(logger.Entries, entry => Assert.DoesNotContain(Recipient, entry.Text));
    }
}
