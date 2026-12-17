using System.Net;
using System.Text.Json;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Email;
using ArturRios.Heimdall.WebApi.Email;
using ArturRios.Util.Test.Attributes;
using Microsoft.Extensions.Logging;

namespace ArturRios.Heimdall.WebApi.Tests;

// FR-SR-16, FR-SR-17: Heimdall sends a scope's email from the scope's sender through Hermes, falls back to its own
// sender when Hermes refuses that one, and asks Hermes which senders it may use.
public class HermesScopeEmailTests
{
    private const string BaseUrl = "http://hermes-api.test:8080";
    private const string ApiKey = "heimdall-hermes-key";
    private const string Recipient = "person@test.local";
    private const string Refusal = """{"data":null,"messages":[],"errors":["This client may not send from this address."],"success":false}""";

    private sealed class StubHandler(params (HttpStatusCode Status, string Body)[] answers) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri? Uri, string? Authorization, string? Content)> Requests { get; } = [];
        public Exception? Failure { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri, request.Headers.Authorization?.ToString(),
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));

            if (Failure is not null)
            {
                throw Failure;
            }

            var (status, body) = answers[Math.Min(Requests.Count, answers.Length) - 1];

            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Text)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }

    private static readonly EmailDeliveryOptions s_options = new() { HermesBaseUrl = BaseUrl, HermesApiKey = ApiKey };

    private static HermesEmailService Service(HttpMessageHandler handler, ILogger<HermesEmailService>? logger = null) =>
        new(new HttpClient(handler), s_options, logger ?? new RecordingLogger<HermesEmailService>());

    private static Dictionary<string, string?> Fields(string content)
    {
        using var sent = JsonDocument.Parse(content);

        return sent.RootElement.EnumerateObject().ToDictionary(field => field.Name, field => field.Value.GetString());
    }

    [UnitFact]
    public async Task GivenASender_WhenSending_ThenTheBodyCarriesSenderAndSenderName()
    {
        // Given
        var handler = new StubHandler((HttpStatusCode.Accepted, ""));

        // When
        var output = await Service(handler).SendEmailAsync(Recipient, "Subject", "Body",
            new EmailSender("moneta@mg.example.com", "Moneta"), CancellationToken.None);

        // Then
        Assert.True(output.Success);
        var fields = Fields(Assert.Single(handler.Requests).Content!);
        Assert.Equal("moneta@mg.example.com", fields["sender"]);
        Assert.Equal("Moneta", fields["senderName"]);
    }

    [UnitFact]
    public async Task GivenOnlyAName_WhenSending_ThenTheBodyCarriesSenderNameAlone()
    {
        // Given
        var handler = new StubHandler((HttpStatusCode.Accepted, ""));

        // When
        await Service(handler).SendEmailAsync(Recipient, "Subject", "Body", new EmailSender(null, "Moneta"),
            CancellationToken.None);

        // Then
        var fields = Fields(Assert.Single(handler.Requests).Content!);
        Assert.False(fields.ContainsKey("sender"));
        Assert.Equal("Moneta", fields["senderName"]);
    }

    [UnitFact]
    public async Task GivenNoSender_WhenSending_ThenTheBodyHasNeitherField()
    {
        // Given
        var handler = new StubHandler((HttpStatusCode.Accepted, ""));

        // When
        await Service(handler).SendEmailAsync(Recipient, "Subject", "Body", null, CancellationToken.None);

        // Then
        Assert.Equal(["to", "subject", "body"], Fields(Assert.Single(handler.Requests).Content!).Keys);
    }

    [UnitFact]
    public async Task GivenHermesRefusesTheSender_WhenSending_ThenItSendsAgainWithoutItAndLogsAWarning()
    {
        // Given
        var handler = new StubHandler((HttpStatusCode.BadRequest, Refusal), (HttpStatusCode.Accepted, ""));
        var logger = new RecordingLogger<HermesEmailService>();

        // When
        var scopeId = Guid.NewGuid();
        var output = await Service(handler, logger).SendEmailAsync(Recipient, "Subject", "Body",
            new EmailSender("moneta@mg.example.com", "Moneta", scopeId), CancellationToken.None);

        // Then — the warning names the scope whose sender to fix, and what the second attempt got
        Assert.True(output.Success);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(["to", "subject", "body"], Fields(handler.Requests[1].Content!).Keys);
        var warning = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Equal(
            $"Hermes refused the sender of scope {scopeId}'s email; sent again from the default sender: 202",
            warning.Text);
        Assert.DoesNotContain(logger.Entries, entry => entry.Text.Contains("moneta@mg.example.com"));
    }

    [UnitFact]
    public async Task GivenHermesRefusesForAnotherReason_WhenSendingWithASender_ThenItDoesNotSendAgain()
    {
        // Given
        var handler = new StubHandler((HttpStatusCode.BadRequest,
            """{"errors":["to must be one valid e-mail address."],"success":false}"""));

        // When
        var output = await Service(handler).SendEmailAsync(Recipient, "Subject", "Body",
            new EmailSender("moneta@mg.example.com", null), CancellationToken.None);

        // Then
        Assert.False(output.Success);
        Assert.Single(handler.Requests);
    }

    [UnitFact]
    public async Task GivenHermesListsSenders_WhenListing_ThenTheAddressesAreReturned()
    {
        // Given
        var handler = new StubHandler((HttpStatusCode.OK,
            """{"data":[{"address":"heimdall@mg.example.com","name":"Heimdall"},{"address":"moneta@mg.example.com","name":null}],"success":true}"""));
        var list = new HermesSenderList(new HttpClient(handler), s_options, new RecordingLogger<HermesSenderList>());

        // When
        var senders = await list.ListAsync(CancellationToken.None);

        // Then
        Assert.Equal(HermesSendersState.Listed, senders.State);
        Assert.Equal(["heimdall@mg.example.com", "moneta@mg.example.com"], senders.Addresses);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal($"{BaseUrl}/api/senders", request.Uri?.ToString());
        Assert.Equal($"Bearer {ApiKey}", request.Authorization);
    }

    [UnitFact]
    public async Task GivenHermesIsDown_WhenListing_ThenTheStateIsUnavailable()
    {
        // Given
        var handler = new StubHandler { Failure = new HttpRequestException("connection refused") };
        var list = new HermesSenderList(new HttpClient(handler), s_options, new RecordingLogger<HermesSenderList>());

        // When
        var senders = await list.ListAsync(CancellationToken.None);

        // Then
        Assert.Equal(HermesSendersState.Unavailable, senders.State);
        Assert.Empty(senders.Addresses);
    }

    [UnitFact]
    public async Task GivenHermesAnswersAnError_WhenListing_ThenTheStateIsUnavailable()
    {
        // Given
        var handler = new StubHandler((HttpStatusCode.Unauthorized, """{"errors":["Unauthorized."]}"""));
        var list = new HermesSenderList(new HttpClient(handler), s_options, new RecordingLogger<HermesSenderList>());

        // When
        var senders = await list.ListAsync(CancellationToken.None);

        // Then
        Assert.Equal(HermesSendersState.Unavailable, senders.State);
    }

    [UnitFact]
    public async Task GivenNoHermes_WhenListing_ThenTheStateIsNotConfigured()
    {
        // When
        var senders = await new UnconfiguredHermesSenderList().ListAsync(CancellationToken.None);

        // Then
        Assert.Equal(HermesSendersState.NotConfigured, senders.State);
    }

    private sealed class ScopeEmailRecorder : IScopeEmailService
    {
        public EmailSender? Sender { get; private set; }
        public int PlainCalls { get; private set; }

        public Task<ArturRios.Output.ProcessOutput> SendEmailAsync(string to, string subject, string body)
        {
            PlainCalls++;

            return Task.FromResult(new ArturRios.Output.ProcessOutput());
        }

        public Task<ArturRios.Output.ProcessOutput> SendEmailAsync(string to, string subject, string body,
            EmailSender? sender, CancellationToken cancellationToken = default)
        {
            Sender = sender;

            return Task.FromResult(new ArturRios.Output.ProcessOutput());
        }
    }

    private sealed class TestSender(ArturRios.Messaging.Email.IEmailService service)
        : MailgunSender(service, new RecordingLogger<TestSender>())
    {
        protected override string Purpose => "test";

        public Task SendAsync(EmailSender? sender) => DeliverAsync(Recipient, "Subject", "Body", sender);
    }

    [UnitFact]
    public async Task GivenAScopeSender_WhenASenderDelivers_ThenTheEmailServiceReceivesIt()
    {
        // Given
        var service = new ScopeEmailRecorder();

        // When
        await new TestSender(service).SendAsync(new EmailSender("moneta@mg.example.com", "Moneta"));

        // Then
        Assert.Equal(new EmailSender("moneta@mg.example.com", "Moneta"), service.Sender);
        Assert.Equal(0, service.PlainCalls);
    }

    [UnitFact]
    public async Task GivenAScopeSender_WhenTheRestrictionLiftNotifierSends_ThenTheEmailServiceReceivesIt()
    {
        // Given
        var service = new ScopeEmailRecorder();
        var notifier = new MailgunRestrictionLiftNotifier(service, new RecordingLogger<MailgunRestrictionLiftNotifier>());

        // When
        var notified = await notifier.NotifyAsync(Recipient, new EmailSender("moneta@mg.example.com", "Moneta"));

        // Then
        Assert.True(notified);
        Assert.Equal(new EmailSender("moneta@mg.example.com", "Moneta"), service.Sender);
        Assert.Equal(0, service.PlainCalls);
    }

    // Hermes before 1.2.0 knows neither field and refuses the whole body for them.
    [UnitFact]
    public async Task GivenAnOlderHermesRefusingTheBody_WhenSendingWithOnlyAName_ThenItSendsAgainWithoutIt()
    {
        // Given
        var handler = new StubHandler(
            (HttpStatusCode.BadRequest,
                """{"errors":["The request body is not a valid send request."],"success":false}"""),
            (HttpStatusCode.Accepted, ""));

        // When
        var output = await Service(handler).SendEmailAsync(Recipient, "Subject", "Body",
            new EmailSender(null, "Moneta", Guid.NewGuid()), CancellationToken.None);

        // Then
        Assert.True(output.Success);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(["to", "subject", "body"], Fields(handler.Requests[1].Content!).Keys);
    }
}
