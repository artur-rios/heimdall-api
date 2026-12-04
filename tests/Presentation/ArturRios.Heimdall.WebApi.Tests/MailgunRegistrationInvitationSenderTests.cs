using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.WebApi.Email;
using ArturRios.Messaging.Email;
using ArturRios.Output;
using ArturRios.Util.Test.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Heimdall.WebApi.Tests;

// Unit tests for MailgunRegistrationInvitationSender (UC-64, FR-RI-14): the link base it chooses — the scope's
// own, else HEIMDALL_REGISTRATION_INVITATION_URL with the scope appended, and for Heimdall
// HEIMDALL_ADMIN_INVITATION_URL — the bare code when there is none, a subject no administrator controls, and a
// delivery failure that never reaches the caller (AF-64j).
public class MailgunRegistrationInvitationSenderTests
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

    private const string Code = "ABCD-EFGH-JKMN-PQRS";

    private static readonly Guid s_scopeId = Guid.Parse("6f1c2b3a-0000-4000-8000-000000000001");
    private static readonly DateTime s_expiresAt = new(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);

    private static readonly EmailDeliveryOptions s_options = new()
    {
        RegistrationInvitationUrl = "https://app.example/join",
        AdminInvitationUrl = "https://admin.example/join",
        CustomerInvitationUrl = "https://ui.example/customer-sign-up"
    };

    private static RegistrationInvitationEmail Email(
        Guid? scopeId, string? scopeLinkBase = null, RegistrationInvitationKinds? kind = null) =>
        new("grace@test.local", Code, scopeId is null ? "Heimdall" : "Acme", "Ada", s_expiresAt, scopeId, scopeLinkBase,
            kind ?? (scopeId is null ? RegistrationInvitationKinds.SystemAdmin : RegistrationInvitationKinds.ScopeUser));

    private static MailgunRegistrationInvitationSender Sender(IEmailService emailService, EmailDeliveryOptions? options = null) =>
        new(emailService, options ?? s_options, NullLogger<MailgunRegistrationInvitationSender>.Instance);

    [UnitFact]
    public async Task GivenAScopeWithItsOwnBase_WhenSent_ThenTheLinkIsTheScopesBaseWithTheCodeAndTheScope()
    {
        // Given
        var emailService = new StubEmailService();

        // When
        await Sender(emailService).SendAsync(Email(s_scopeId, "https://acme.example/join?lang=en"));

        // Then
        Assert.Equal("grace@test.local", emailService.To);
        Assert.Equal(RegistrationInvitationText.Subject, emailService.Subject);
        Assert.Contains($"https://acme.example/join?lang=en&code={Code}&scope={s_scopeId}", emailService.Body);
        Assert.DoesNotContain("https://app.example/join", emailService.Body);
    }

    [UnitFact]
    public async Task GivenAScopeWithoutABase_WhenSent_ThenTheLinkIsTheGlobalBaseWithTheCodeAndTheScope()
    {
        // Given
        var emailService = new StubEmailService();

        // When
        await Sender(emailService).SendAsync(Email(s_scopeId));

        // Then
        Assert.Contains($"https://app.example/join?code={Code}&scope={s_scopeId}", emailService.Body);
    }

    [UnitFact]
    public async Task GivenAHeimdallInvitation_WhenSent_ThenTheLinkIsTheAdminBaseWithTheCodeOnly()
    {
        // Given
        var emailService = new StubEmailService();

        // When
        await Sender(emailService).SendAsync(Email(null));

        // Then
        Assert.Contains($"https://admin.example/join?code={Code}", emailService.Body);
        Assert.DoesNotContain("scope=", emailService.Body);
        Assert.DoesNotContain("https://app.example/join", emailService.Body);
    }

    [UnitTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenNoBaseConfigured_WhenSent_ThenTheBodyCarriesTheCodeAlone(bool forScope)
    {
        // Given
        var emailService = new StubEmailService();

        // When
        await Sender(emailService, new EmailDeliveryOptions()).SendAsync(Email(forScope ? s_scopeId : null));

        // Then
        Assert.Contains(Code, emailService.Body);
        Assert.DoesNotContain("http", emailService.Body);
        Assert.DoesNotContain("code=", emailService.Body);
    }

    [UnitFact]
    public async Task GivenAnInviterNameWithALineBreak_WhenSent_ThenTheSubjectIsUntouchedAndTheNameIsOneLine()
    {
        // Given
        var emailService = new StubEmailService();

        // When
        await Sender(emailService).SendAsync(Email(s_scopeId) with { InviterName = "Ada\r\nBcc: x@evil.example" });

        // Then
        Assert.Equal(RegistrationInvitationText.Subject, emailService.Subject);
        Assert.Contains("Ada Bcc: x@evil.example invited you", emailService.Body);
    }

    [UnitFact]
    public async Task GivenTheEmailServiceThrows_WhenSent_ThenTheFailureDoesNotReachTheCaller()
    {
        // Given
        var emailService = new StubEmailService { ExceptionToThrow = new HttpRequestException("unreachable") };

        // When
        var exception = await Record.ExceptionAsync(() => Sender(emailService).SendAsync(Email(s_scopeId)));

        // Then
        Assert.Null(exception);
    }

    // FR-RI-25: a customer's invitation says what it is for and links to the customer sign-up page.

    [UnitFact]
    public async Task GivenACustomerInvitation_WhenSent_ThenTheLinkIsTheCustomerBaseWithTheCodeOnly()
    {
        // Given
        var emailService = new StubEmailService();

        // When
        await Sender(emailService).SendAsync(Email(null, kind: RegistrationInvitationKinds.Customer));

        // Then
        Assert.Contains($"https://ui.example/customer-sign-up?code={Code}", emailService.Body);
        Assert.DoesNotContain("https://admin.example/join", emailService.Body);
        Assert.Contains("invited you to become a Heimdall customer", emailService.Body);
        Assert.DoesNotContain("System Admin", emailService.Body);
    }

    [UnitFact]
    public async Task GivenACustomerInvitationAndNoCustomerBase_WhenSent_ThenTheBodyCarriesTheCodeAlone()
    {
        // Given — the admin base is set, but it is the System Admin page, not the customer one
        var emailService = new StubEmailService();
        var options = new EmailDeliveryOptions { AdminInvitationUrl = "https://admin.example/join" };

        // When
        await Sender(emailService, options).SendAsync(Email(null, kind: RegistrationInvitationKinds.Customer));

        // Then
        Assert.Contains(Code, emailService.Body);
        Assert.DoesNotContain("http", emailService.Body);
    }
}
