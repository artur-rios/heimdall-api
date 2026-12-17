using ArturRios.Heimdall.Domain.Email;
using ArturRios.Messaging.Email;
using ArturRios.Output;

namespace ArturRios.Heimdall.WebApi.Email;

/// <summary>An <see cref="IEmailService" /> that can send from a scope's chosen sender (FR-SR-17).</summary>
public interface IScopeEmailService : IEmailService
{
    /// <summary>
    ///     Sends from <paramref name="sender" /> when given, else from Heimdall's own sender. A sender the email service
    ///     refuses is dropped and the message sent again from Heimdall's own.
    /// </summary>
    Task<ProcessOutput> SendEmailAsync(string to, string subject, string body, EmailSender? sender,
        CancellationToken cancellationToken = default);
}
