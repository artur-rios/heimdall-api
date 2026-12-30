using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Shared.Security;

namespace ArturRios.Heimdall.WebApi.Email;

/// <summary>
///     Stand-in <see cref="ICustomerNoticeSender" /> for environments where Hermes is not configured, matching the other
///     logging senders. Production refuses to start without delivery configured, so this never runs there.
/// </summary>
public class LoggingCustomerNoticeSender(ILogger<LoggingCustomerNoticeSender> logger) : ICustomerNoticeSender
{
    public Task<bool> SendAsync(string email, CustomerNoticeContent content)
    {
        logger.LogInformation("Customer notice {Kind} issued for {EmailRef}", content.Kind, LogSafeEmail.Reference(email));

        return Task.FromResult(true);
    }
}
